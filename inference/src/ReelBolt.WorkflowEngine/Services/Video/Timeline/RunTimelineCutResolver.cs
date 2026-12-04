using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>A deterministic refusal of the cut resolution: its named code, its message and whether a retry could change the answer.</summary>
public sealed class RunTimelineCutRefusal(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}

/// <summary>The resolved cut: the decision it read, the compile-shaped spans and the kept data the fold lays clips from.</summary>
public sealed record RunTimelineCutResolution(
    VideoEditDecisionOutput Decision,
    IReadOnlyList<VideoCompileStepExecutor.ResolvedSpan> Spans,
    IReadOnlyList<AnchorResolvedSpan> Kept);

/// <summary>
/// Resolves the run's cut from the analysis artifact and the story decision with the shared cut planner's pure stages, in the exact order
/// and with the exact values the compile uses for its plain path (normalisation, whole-shot and target-length fit, sentence and speech-safe
/// cuts, the sentence-end snap and the frame quantisation). Stages the first slice does not carry — beat sync, dynamics, generated clips and
/// event cuts — are refused by name rather than guessed. Pure: every argument and result, no storage and no clock.
/// </summary>
public static class RunTimelineCutResolver
{
    private static readonly ICutPlanner Planner = CutPlanner.Default;

    public static RunTimelineCutResolution Resolve(
        StepExecutionContext context, VideoAnalysisArtifact artifact, VideoEditDecisionOutput decision, VideoCompileStepConfig config)
    {
        RefuseUncarriedStages(config);

        decision.Keep ??= [];
        if (decision.Keep.Count == 0)
            throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED", "The editorial decision keeps no footage, so there is no cut to resolve.");

        HashSet<string> offeredIdSet = config.KeepWholeSources
            ? new(artifact.Shots.Select(s => s.Id), StringComparer.Ordinal)
            : new(artifact.OfferedIds, StringComparer.Ordinal);
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes = VideoCompileStepExecutor.BuildIdTimeIndex(artifact);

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
                throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED",
                    $"The editorial decision names '{badId}', which was not among the ids offered to it.");
            }

            (double fromStart, double fromEnd, int fromSourceIndex) = idTimes[span.FromId];
            (double toStart, double toEnd, int toSourceIndex) = idTimes[span.ToId];

            if (fromSourceIndex != toSourceIndex &&
                VideoCompileStepExecutor.SplitAcrossSources(span, offeredOrder, idTimes) is { Count: > 0 } pieces)
            {
                rawSpans.AddRange(pieces);
                continue;
            }

            if (fromSourceIndex != toSourceIndex)
                throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED",
                    $"The keep span '{span.FromId}'..'{span.ToId}' crosses two source clips.");

            if (toEnd <= fromStart)
            {
                double coverStart = Math.Min(fromStart, toStart);
                double coverEnd = Math.Max(fromEnd, toEnd);
                double gapSec = fromStart - toEnd;
                if (coverEnd <= coverStart)
                    throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED",
                        $"The keep span '{span.FromId}'..'{span.ToId}' resolves to a non-positive duration.");
                if (gapSec > SentenceCuts.SnapToleranceSec)
                    throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED",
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
            throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED",
                "After padding, clamping and the minimum length no segments remained to resolve.");

        if (config.TargetDurationSec > 0 && config.TargetDurationMode == TargetDurationMode.WholeShots)
            (finalSpans, _) = Planner.FitWholeShots(finalSpans, config.TargetDurationSec);

        if (config.TargetDurationSec > 0 && config.TargetDurationMode != TargetDurationMode.WholeShots)
        {
            List<double> before = finalSpans.Select(sp => sp.End - sp.Start).ToList();
            IReadOnlyList<double> floors = VideoCompileStepExecutor.NarrationSpanFloors(context, config, artifact, finalSpans);
            List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> fittedSpans;
            if (config.SnapCutsToSpeech)
            {
                HashSet<int> fitSkip = new(artifact.Sources?.Where(si => si.IsComposition).Select(si => si.SourceIndex) ?? []);
                Dictionary<int, IReadOnlyList<SpeechUnit>> fitUnits = Planner.BuildSentenceUnits(artifact, finalSpans.Select(sp => sp.SourceIndex).Distinct(), fitSkip);
                Dictionary<string, (double Start, double End, int SourceIndex)> keepRanges = Planner.BuildKeepRanges(decision.Keep, idTimes);
                (fittedSpans, _) = Planner.FitUnitLength(finalSpans, fitUnits, floors, config.TargetDurationSec, keepRanges);
            }
            else
            {
                List<double> plain = Planner.PlanTargetLength(before, floors, config.TargetDurationSec);
                fittedSpans = finalSpans.Select((sp, i) => (sp.Start, sp.Start + plain[i], sp.SourceIndex, sp.OriginIds)).ToList();
            }

            finalSpans = fittedSpans;
        }

        if (config.SnapCutsToSpeech)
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

            if (finalSpans.Count > 0)
            {
                int lastSource = finalSpans[^1].SourceIndex;
                bool composition = artifact.Sources?.Any(si => si.IsComposition && si.SourceIndex == lastSource) == true;
                if (!composition && artifact.Words.Any(w => w.SourceIndex == lastSource))
                {
                    Dictionary<int, IReadOnlyList<SpeechUnit>> endUnits = Planner.BuildSentenceUnits(artifact, [lastSource], new HashSet<int>());
                    (finalSpans, _) = Planner.SnapSentenceEnd(
                        finalSpans, endUnits,
                        new Dictionary<int, double> { [lastSource] = SourceMedia(artifact, lastSource).DurationSec },
                        config.TargetDurationSec > 0 ? config.TargetDurationSec : null);
                }
            }
        }

        if (finalSpans.Count == 0)
            throw new RunTimelineCutRefusal("RENDER_PART_UNSUPPORTED", "The cut planner produced no span to play.");

        List<VideoCompileStepExecutor.ResolvedSpan> spans = finalSpans.Select(s =>
        {
            VideoAnalysisMedia sourceMedia = SourceMedia(artifact, s.SourceIndex);
            int fpsNum = sourceMedia.FpsNum;
            int fpsDen = sourceMedia.FpsDen;
            if (fpsNum <= 0 || fpsDen <= 0)
                return new VideoCompileStepExecutor.ResolvedSpan(s.Start, s.End, s.Start, s.End, 0, 0, s.SourceIndex, s.OriginIds);

            long startFrame = VideoCompileStepExecutor.ToStartFrame(s.Start, fpsNum, fpsDen);
            long endFrame = VideoCompileStepExecutor.ToEndFrame(s.End, fpsNum, fpsDen);
            return new VideoCompileStepExecutor.ResolvedSpan(
                s.Start, s.End, VideoCompileStepExecutor.FrameToSec(startFrame, fpsNum, fpsDen),
                VideoCompileStepExecutor.FrameToSec(endFrame, fpsNum, fpsDen), startFrame, endFrame, s.SourceIndex, s.OriginIds);
        }).ToList();

        List<SeamPlan> hardCuts = [.. Enumerable.Range(0, Math.Max(0, spans.Count - 1))
            .Select(i => new SeamPlan(i, SeamTreatment.HardCut, 0, 0, string.Empty, 0, string.Empty))];
        IReadOnlyList<AnchorResolvedSpan> kept = VideoCompileStepExecutor.BuildResolvedSpans(spans, OutputTimeline.Build(spans, hardCuts));
        return new RunTimelineCutResolution(decision, spans, kept);
    }

    private static void RefuseUncarriedStages(VideoCompileStepConfig config)
    {
        if (config.BeatSync != VideoBeatSync.Off)
            throw new RunTimelineCutRefusal("RENDER_SETTING_UNAVAILABLE", "Beat-synced cuts are not carried by the run-timeline resolver yet.");
        if (config.EnableGeneratedClips && config.Mode == VideoCompileMode.Reencode && config.GeneratedClips is null)
            throw new RunTimelineCutRefusal("RENDER_SETTING_UNAVAILABLE", "Generated clips are enabled but no generated-clip manifest is named.");
        if (config.EnableGeneratedClips && config.Mode != VideoCompileMode.Reencode)
            throw new RunTimelineCutRefusal("RENDER_SETTING_UNAVAILABLE", "Generated clips need a re-encode, which this compile does not use.");
        if (config.Dynamics is { Enabled: true } && config.Mode == VideoCompileMode.Reencode)
            throw new RunTimelineCutRefusal("RENDER_SETTING_UNAVAILABLE", "Dynamic-edit cuts are not carried by the run-timeline resolver yet.");
    }

    private static VideoAnalysisMedia SourceMedia(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.Media ?? artifact.Media;
}
