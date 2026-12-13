using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>A deterministic refusal of the cut resolution: its named code, its message and whether a retry could change the answer.</summary>
public sealed class RunTimelineCutRefusal(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}

/// <summary>The music a beat-synced or dynamic cut places its cuts on: the resolved grid and how far a cold open shifts the body against the music.</summary>
public sealed record RunTimelineCutMusic(ResolvedMusicGrid Grid, double BodyShiftSec);

/// <summary>The resolved cut: the decision it read, the compile-shaped spans and the kept data the fold lays clips from.</summary>
public sealed record RunTimelineCutResolution(
    VideoEditDecisionOutput Decision,
    IReadOnlyList<ResolvedSpan> Spans,
    IReadOnlyList<AnchorResolvedSpan> Kept);

/// <summary>
/// Resolves the run's cut from the analysis artifact and the story decision with the shared cut planner's pure stages, in the exact order
/// and with the exact values the compile uses for its plain path (normalisation, whole-shot and target-length fit, sentence and speech-safe
/// cuts, the sentence-end snap and the frame quantisation), plus the beat-synced cut and the dynamic edit's spans, speeds, flashes and whips
/// through the stages the compile itself calls. The music grid the beat stages need is resolved by the caller and passed in
/// (<see cref="RunTimelineCutMusic"/>). Pure: every argument and result, no storage and no clock.
/// </summary>
public static class RunTimelineCutResolver
{
    private static readonly ICutPlanner Planner = CutPlanner.Default;

    public static RunTimelineCutResolution Resolve(
        StepExecutionContext context, VideoAnalysisArtifact artifact, VideoEditDecisionOutput decision, RunTimelineStepConfig config,
        RunTimelineCutMusic? music = null, IReadOnlyList<RunTimelineAlternationClip>? alternationClips = null)
    {
        RefuseInvalidGeneratedClipSettings(config);
        IReadOnlyList<RunTimelineAlternationClip> alternation = alternationClips ?? [];
        HashSet<int> alternationSources = [.. alternation.Select(c => c.SourceIndex)];
        bool dynamicsOn = config.Dynamics is { Enabled: true } && config.Mode == RunTimelineMode.Reencode;

        decision.Keep ??= [];
        if (decision.Keep.Count == 0)
            throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid, "The editorial decision keeps no footage, so there is no cut to resolve.");

        HashSet<string> offeredIdSet = config.KeepWholeSources
            ? new(artifact.Shots.Select(s => s.Id), StringComparer.Ordinal)
            : new(artifact.OfferedIds, StringComparer.Ordinal);
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes = RunTimelinePlanner.BuildIdTimeIndex(artifact);
        foreach (RunTimelineAlternationClip clip in alternation)
            idTimes[clip.ClipId] = (0, clip.Media.DurationSec, clip.SourceIndex);

        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> rawSpans = new(decision.Keep.Count);
        IReadOnlyList<string> offeredOrder = config.KeepWholeSources ? artifact.Shots.Select(sh => sh.Id).ToList() : artifact.OfferedIds;
        List<System.Text.Json.Nodes.JsonObject> eventCuts = [];
        foreach (VideoEditKeepSpan span in decision.Keep)
        {
            if (config.CutOnEvents &&
                EventCutBoundaries.ResolveSpan(artifact, span, idTimes, offeredIdSet, idx => (double)SourceMedia(artifact, idx).FpsNum / Math.Max(1, SourceMedia(artifact, idx).FpsDen), eventCuts) is { } eventSpan)
            {
                if (eventSpan.ErrorCode is not null)
                    throw new RunTimelineCutRefusal(eventSpan.ErrorCode, eventSpan.Message!);
                rawSpans.Add((eventSpan.Start, eventSpan.End, eventSpan.SourceIndex, new[] { span.FromId }));
                continue;
            }

            if (!offeredIdSet.Contains(span.FromId) || !offeredIdSet.Contains(span.ToId))
            {
                string badId = !offeredIdSet.Contains(span.FromId) ? span.FromId : span.ToId;
                throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid,
                    $"The editorial decision names '{badId}', which was not among the ids offered to it.");
            }

            (double fromStart, double fromEnd, int fromSourceIndex) = idTimes[span.FromId];
            (double toStart, double toEnd, int toSourceIndex) = idTimes[span.ToId];

            if (fromSourceIndex != toSourceIndex &&
                RunTimelinePlanner.SplitAcrossSources(span, offeredOrder, idTimes) is { Count: > 0 } pieces)
            {
                rawSpans.AddRange(pieces);
                continue;
            }

            if (fromSourceIndex != toSourceIndex)
                throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid,
                    $"The keep span '{span.FromId}'..'{span.ToId}' crosses two source clips.");

            if (toEnd <= fromStart)
            {
                double coverStart = Math.Min(fromStart, toStart);
                double coverEnd = Math.Max(fromEnd, toEnd);
                double gapSec = fromStart - toEnd;
                if (coverEnd <= coverStart)
                    throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid,
                        $"The keep span '{span.FromId}'..'{span.ToId}' resolves to a non-positive duration.");
                if (gapSec > SentenceCuts.SnapToleranceSec)
                    throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid,
                        $"The keep span '{span.FromId}'..'{span.ToId}' ends well before it starts.");
                rawSpans.Add((coverStart, coverEnd, fromSourceIndex, new[] { span.FromId }));
                continue;
            }

            rawSpans.Add((fromStart, toEnd, fromSourceIndex, new[] { span.FromId }));
        }

        double prePadSec = Math.Max(0, config.PrePaddingMs) / 1000.0;
        double postPadSec = Math.Max(0, config.PostPaddingMs) / 1000.0;
        double minSegmentSec = Math.Max(0, config.MinSegmentMs) / 1000.0;
        List<int> normalisedSources = [.. rawSpans.Select(s => s.SourceIndex).Distinct()];
        SpanNormalisationResult normalised = Planner.NormaliseSpans(new SpanNormalisationInput(
            rawSpans,
            KeepOrderAsListed: config.KeepOrder == VideoKeepOrder.AsListed,
            ReorderPermitted: config.ReorderPermitted,
            AllowEditorOrder: config.AllowEditorOrder,
            DecisionOrder: decision.Order,
            PrePaddingSec: prePadSec,
            PostPaddingSec: postPadSec,
            MinSegmentSec: minSegmentSec,
            MaxSegments: config.MaxSegments,
            SourceDurations: normalisedSources.ToDictionary(i => i, i => SourceMedia(artifact, i).DurationSec),
            CompositionSources: normalisedSources.Where(i => artifact.Sources?.FirstOrDefault(src => src.SourceIndex == i)?.IsComposition == true).ToHashSet()));

        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> finalSpans = [.. normalised.Spans];
        if (finalSpans.Count == 0)
            throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid,
                "After padding, clamping and the minimum length no segments remained to resolve.");

        if (config.TargetDurationSec > 0 && config.TargetDurationMode == TargetDurationMode.WholeShots)
            (finalSpans, _) = Planner.FitWholeShots(finalSpans, config.TargetDurationSec);

        List<double>? footageBeforeFit = null;
        if (config.TargetDurationSec > 0 && config.TargetDurationMode != TargetDurationMode.WholeShots)
        {
            List<double> before = finalSpans.Select(sp => sp.End - sp.Start).ToList();
            IReadOnlyList<double> floors = RunTimelinePlanner.NarrationSpanFloors(context, config, artifact, finalSpans);
            UnitFitReport? unitFit = null;
            List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> fittedSpans;
            if (config.SnapCutsToSpeech)
            {
                HashSet<int> fitSkip = new(artifact.Sources?.Where(si => si.IsComposition).Select(si => si.SourceIndex) ?? []);
                Dictionary<int, IReadOnlyList<SpeechUnit>> fitUnits = Planner.BuildSentenceUnits(artifact, finalSpans.Select(sp => sp.SourceIndex).Distinct(), fitSkip);
                Dictionary<string, (double Start, double End, int SourceIndex)> keepRanges = Planner.BuildKeepRanges(decision.Keep, idTimes);
                (fittedSpans, unitFit) = Planner.FitUnitLength(finalSpans, fitUnits, floors, config.TargetDurationSec, keepRanges);
            }
            else
            {
                List<double> plain = Planner.PlanTargetLength(before, floors, config.TargetDurationSec);
                fittedSpans = finalSpans.Select((sp, i) => (sp.Start, sp.Start + plain[i], sp.SourceIndex, sp.OriginIds)).ToList();
            }

            List<double> fitted = fittedSpans.Select(sp => sp.End - sp.Start).ToList();
            List<double> footage = unitFit is { FootageBeforeSec.Count: > 0 } && unitFit.FootageBeforeSec.Count == fittedSpans.Count ? [.. unitFit.FootageBeforeSec] : before;
            if (before.Sum() - fitted.Sum() > 1e-3 || unitFit is { Spans.Count: > 0 })
            {
                finalSpans = fittedSpans;
                footageBeforeFit = footage;
            }
        }

        List<(double StartSec, int SourceIndex)> shotStarts = [.. artifact.Shots.Where(sh => idTimes.ContainsKey(sh.Id)).Select(sh => (idTimes[sh.Id].Start, idTimes[sh.Id].SourceIndex))];
        if (dynamicsOn && config.Dynamics!.KeepSceneBoundaries)
            (finalSpans, footageBeforeFit) = DynamicsCompileStage.SplitAtBoundaries(finalSpans, footageBeforeFit, shotStarts);

        bool beatApplied = false;
        if (config.BeatSync != VideoBeatSync.Off)
        {
            ResolvedMusicGrid grid = music?.Grid ?? new ResolvedMusicGrid(null, MusicGridResolver.AnalysisSource, null, null, "no_beat_grid");
            IReadOnlyList<double> narrationFloors = grid.Grid is null ? [] : RunTimelinePlanner.NarrationSpanFloors(context, config, artifact, finalSpans);
            BeatSyncCutResult synced = BeatSyncCutStage.Apply(config, finalSpans, grid, narrationFloors, footageBeforeFit, music?.BodyShiftSec ?? 0);
            finalSpans = synced.Spans;
            beatApplied = synced.Applied;
        }

        if (config.SnapCutsToSpeech && !beatApplied)
        {
            HashSet<int> sentenceSkip = new(artifact.Sources?.Where(si => si.IsComposition).Select(si => si.SourceIndex) ?? []);
            Dictionary<int, IReadOnlyList<SpeechUnit>> sentenceUnits = Planner.BuildSentenceUnits(artifact, finalSpans.Select(sp => sp.SourceIndex).Distinct(), sentenceSkip);
            if (sentenceUnits.Count > 0)
            {
                (finalSpans, _) = Planner.SnapSentenceCuts(
                    finalSpans, sentenceUnits,
                    finalSpans.Select(sp => sp.SourceIndex).Distinct().ToDictionary(idx => idx, idx => SourceMedia(artifact, idx).DurationSec));
            }

            HashSet<int> speechSkip = new(artifact.Sources?.Where(si => si.IsComposition).Select(si => si.SourceIndex) ?? []);
            List<SpeechToken> speechTokens = [];
            foreach (IGrouping<int, VideoAnalysisWord> g in artifact.Words.GroupBy(w => w.SourceIndex))
                speechTokens.AddRange(g.Select(w => new SpeechToken(w.StartSec, w.EndSec, g.Key)));
            HashSet<int> wordSources = speechTokens.Select(t => t.SourceIndex).ToHashSet();
            speechTokens.AddRange(artifact.Segments.Where(sg => !wordSources.Contains(sg.SourceIndex))
                .Select(sg => new SpeechToken(sg.StartSec, sg.EndSec, sg.SourceIndex)));
            Dictionary<int, double> speechDurations = finalSpans.Select(sp => sp.SourceIndex).Distinct()
                .ToDictionary(idx => idx, idx => SourceMedia(artifact, idx).DurationSec);
            (finalSpans, _) = Planner.SnapSpeechSafeCuts(
                finalSpans, speechTokens,
                artifact.SilenceSpans.Select(sl => new SilenceInterval(sl.StartSec, sl.EndSec, sl.SourceIndex)).ToList(),
                speechDurations, speechSkip, minSegmentSec,
                config.TargetDurationSec > 0 ? config.TargetDurationSec : null);
        }

        DynamicsStageResult? dynamicsStage = null;
        if (dynamicsOn)
        {
            MusicBeatAnalysis? dynGrid = music?.Grid.Grid;
            string? dynGridReason = music is null ? "music_not_enabled" : music.Grid.Reason;
            if (dynGrid is not null)
                dynGrid = MusicFilmTime.ToBodyTime(dynGrid, music!.BodyShiftSec, out _);
            DynamicsStageResult dyn = DynamicsCompileStage.Run(
                finalSpans, config.Dynamics!, config.MuteSourceAudio, decision.Dynamics, dynGrid, dynGridReason, shotStarts,
                id => idTimes.TryGetValue(id, out var t) ? t : null,
                idx => { VideoAnalysisMedia m = SourceMedia(artifact, idx); return (m.FpsNum, m.FpsDen); },
                filmSec: config.TargetDurationSec,
                ownedMoments: RunTimelinePlanner.EventOwnedMoments(config, artifact));
            dynamicsStage = DynamicsCompileStage.CapSegments(dyn, Math.Clamp(config.MaxSegments, 1, 500));
            finalSpans = dynamicsStage.Spans;
        }

        if (config.SnapCutsToSpeech && finalSpans.Count > 0)
        {
            int lastSource = finalSpans[^1].SourceIndex;
            bool composition = artifact.Sources?.Any(si => si.IsComposition && si.SourceIndex == lastSource) == true || alternationSources.Contains(lastSource);
            if (!composition && artifact.Words.Any(w => w.SourceIndex == lastSource))
            {
                Dictionary<int, IReadOnlyList<SpeechUnit>> endUnits = Planner.BuildSentenceUnits(artifact, [lastSource], new HashSet<int>());
                (finalSpans, _) = Planner.SnapSentenceEnd(
                    finalSpans, endUnits,
                    new Dictionary<int, double> { [lastSource] = SourceMedia(artifact, lastSource).DurationSec },
                    config.TargetDurationSec > 0 ? config.TargetDurationSec : null,
                    dynamicsStage?.Speeds,
                    allowMove: !beatApplied);
            }
        }

        if (finalSpans.Count == 0)
            throw new RunTimelineCutRefusal(RenderInputRefusals.DecisionInvalid, "The cut planner produced no span to play.");

        List<ResolvedSpan> spans = finalSpans.Select((s, spanIdx) =>
        {
            double speed = dynamicsStage?.Speeds is { } speeds && spanIdx < speeds.Count ? speeds[spanIdx] : 1.0;
            IReadOnlyList<(int Frame, string Color)>? flashes = dynamicsStage?.Flashes is { } all && spanIdx < all.Count && all[spanIdx].Count > 0 ? all[spanIdx] : null;
            DynamicsWhip? whipOut = dynamicsStage?.Whips?.FirstOrDefault(w => w.SpanIndex == spanIdx + 1);
            DynamicsWhip? whipIn = dynamicsStage?.Whips?.FirstOrDefault(w => w.SpanIndex == spanIdx);
            VideoAnalysisMedia sourceMedia = SourceMedia(artifact, s.SourceIndex);
            bool onProgramGrid = dynamicsStage is { FpsNum: > 0, FpsDen: > 0 };
            int fpsNum = onProgramGrid ? dynamicsStage!.FpsNum : sourceMedia.FpsNum;
            int fpsDen = onProgramGrid ? dynamicsStage!.FpsDen : sourceMedia.FpsDen;
            if (fpsNum <= 0 || fpsDen <= 0)
                return new ResolvedSpan(s.Start, s.End, s.Start, s.End, 0, 0, s.SourceIndex, s.OriginIds);

            long startFrame, endFrame;
            if (onProgramGrid)
            {
                startFrame = RunTimelinePlanner.SnapToFrame(s.Start, fpsNum, fpsDen);
                endFrame = Math.Max(startFrame + 1, RunTimelinePlanner.SnapToFrame(s.End, fpsNum, fpsDen));
            }
            else if (config.SnapCutsToSpeech && !beatApplied && SpeechFrameSnap.SpeechOf(artifact, s.SourceIndex) is { Count: > 0 } speech)
            {
                (startFrame, endFrame) = SpeechFrameSnap.Frames(
                    s.Start, s.End, fpsNum, fpsDen, speech);
            }
            else
            {
                startFrame = RunTimelinePlanner.ToStartFrame(s.Start, fpsNum, fpsDen);
                endFrame = RunTimelinePlanner.ToEndFrame(s.End, fpsNum, fpsDen);
            }

            if (!onProgramGrid)
                endFrame = RunTimelinePlanner.ClampEndFrameToSource(endFrame, startFrame, sourceMedia.DurationSec, fpsNum, fpsDen);

            return new ResolvedSpan(
                s.Start, s.End, RunTimelinePlanner.FrameToSec(startFrame, fpsNum, fpsDen),
                RunTimelinePlanner.FrameToSec(endFrame, fpsNum, fpsDen), startFrame, endFrame, s.SourceIndex, s.OriginIds,
                speed, flashes, whipOut?.Frames ?? 0, whipIn?.Frames ?? 0, whipOut?.Word ?? whipIn?.Word);
        }).ToList();

        List<SeamPlan> hardCuts = [.. Enumerable.Range(0, Math.Max(0, spans.Count - 1))
            .Select(i => new SeamPlan(i, SeamTreatment.HardCut, 0, 0, string.Empty, 0, string.Empty))];
        IReadOnlyList<AnchorResolvedSpan> kept = CarryAlternation(
            RunTimelinePlanner.BuildResolvedSpans(spans, OutputTimeline.Build(spans, hardCuts)), alternation);
        return new RunTimelineCutResolution(decision, spans, kept);
    }

    /// <summary>Marks every span cut from an alternation clip with the clip's file and the alternation purpose, so the fold lays the clip's picture alone.</summary>
    public static IReadOnlyList<AnchorResolvedSpan> CarryAlternation(IReadOnlyList<AnchorResolvedSpan> kept, IReadOnlyList<RunTimelineAlternationClip> alternation)
    {
        if (alternation.Count == 0) return kept;
        Dictionary<int, Guid> files = alternation.ToDictionary(c => c.SourceIndex, c => c.FileId);
        return [.. kept.Select(s => files.TryGetValue(s.SourceIndex, out Guid file)
            ? s with { FileId = file, Purpose = AnchorResolvedSpanKinds.AlternationPurpose }
            : s)];
    }

    private static void RefuseInvalidGeneratedClipSettings(RunTimelineStepConfig config)
    {
        if (config.EnableGeneratedClips && config.Mode == RunTimelineMode.Reencode && config.GeneratedClips is null)
            throw new RunTimelineCutRefusal(RenderInputRefusals.GeneratedManifestMissing, "Generated clips are enabled but no generated-clip manifest is named.");
        if (config.EnableGeneratedClips && config.Mode != RunTimelineMode.Reencode)
            throw new RunTimelineCutRefusal(RenderInputRefusals.GeneratedClipsNeedReencode, "Generated clips need a re-encode, and this video step copies the footage.");
    }

    private static VideoAnalysisMedia SourceMedia(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.Media ?? artifact.Media;
}
