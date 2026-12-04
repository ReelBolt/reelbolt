using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.VideoEvents;

/// <summary>
/// The word renderers of the bounded analysis view: one shot, caption, look group, placement, insert region, tracked
/// object, overlay window, media offer and source, as the agents read them. Shared by the VideoAnalyze step (the full
/// view) and the analysis read tools, so a tool returns exactly the words the full view would have carried.
/// </summary>
public static class VideoViewNodes
{
    /// <summary>
    /// One entry of <c>view.sources[]</c>: the source's index and length, whether it is a designed composition, the
    /// generated take it stands for and (docs/design/avatar-objects.md) the project's people and objects that take
    /// shows, names and kinds only: what the dailies room judges a subject's likeness by. Each optional key is written
    /// only when set, so every earlier view is byte-identical.
    /// </summary>
    public static JsonNode SourceViewNode(VideoAnalysisSourceInfo s)
    {
        var node = new JsonObject
        {
            ["src"] = s.SourceIndex,
            ["durationSec"] = s.Media.DurationSec
        };
        if (s.IsComposition)
            node["composition"] = true;
        if (s.ClipId is not null)
            node["clipId"] = s.ClipId;
        if (s.Subjects is { Count: > 0 } subjects)
            node["subjects"] = new JsonArray([.. subjects.Select(x =>
            {
                var subject = new JsonObject { ["name"] = x.Name, ["kind"] = x.Kind };
                if (x.Fidelity is not null)
                    subject["fidelity"] = x.Fidelity;
                return (JsonNode)subject;
            })]);
        return node;
    }

    /// <summary>
    /// A user-supplied file name is untrusted text. It never reaches a prompt verbatim: control
    /// characters, newlines and bidi/zero-width characters are removed, whitespace is collapsed and
    /// the result is capped. A name with nothing safe left becomes its opaque id.
    /// </summary>
    public static string SanitizeUserName(string? value, string fallback, int maxChars = 80)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var builder = new System.Text.StringBuilder(Math.Min(value.Length, maxChars));
        bool lastWasSpace = false;
        foreach (char c in value)
        {
            if (char.IsControl(c) || IsBidiOrZeroWidth(c))
                continue;

            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace && builder.Length > 0)
                    builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            builder.Append(c);
            lastWasSpace = false;
            if (builder.Length >= maxChars)
                break;
        }

        string result = builder.ToString().Trim();
        return result.Length == 0 ? fallback : result;
    }

    public static bool IsBidiOrZeroWidth(char c) =>
        c is '​' or '‌' or '‍' or '‎' or '‏'
            or '‪' or '‫' or '‬' or '‭' or '‮'
            or '⁠' or '⁡' or '⁢' or '⁣' or '⁤'
            or '⁦' or '⁧' or '⁨' or '⁩'
            or '﻿';

    /// <summary>
    /// The offered pictures/videos, as the OverlayPlanner sees them (design §5.3): the id, the
    /// name, the kind and the facts needed to choose between a card and a corner. Deliberately NO
    /// <c>projectFileId</c> and NO storage key — the compile step resolves the artifact's snapshot
    /// itself, so the model never sees or needs one.
    /// </summary>
    public static JsonArray MediaOffersNode(IReadOnlyList<VideoAnalysisMediaOffer>? offers) =>
        new((offers ?? [])
            .Select(o => (JsonNode)new JsonObject
            {
                ["id"] = o.Id,
                ["name"] = SanitizeUserName(o.Name, o.Id),
                ["kind"] = o.Kind,
                ["width"] = o.Width,
                ["height"] = o.Height,
                ["aspect"] = o.Aspect,
                ["orientation"] = o.Orientation,
                ["durationSec"] = o.DurationSec,
                ["fromUser"] = o.FromUser
            })
            .ToArray());

    /// <summary>
    /// The offered moments, as the OverlayPlanner sees them (design §5.3): the id, the shot it sits
    /// in and the source-clock window. Deliberately no suitability score the model could misread as
    /// a requirement — the compile maps the window through the cut regardless.
    /// </summary>
    public static JsonArray OverlayWindowsNode(IReadOnlyList<VideoAnalysisOverlayWindow>? windows) =>
        new((windows ?? [])
            .Select(w => (JsonNode)new JsonObject
            {
                ["id"] = w.Id,
                ["shotId"] = w.ShotId,
                ["startSec"] = Round2(w.StartSec),
                ["endSec"] = Round2(w.EndSec)
            })
            .ToArray());

    /// <summary>
    /// <c>detail == None</c> produces exactly today's (pre-Phase-1) shot shape — no <c>v</c>/<c>a</c>
    /// key at all — so existing golden-output-shaped tests never need updating for the
    /// "no visual data" case. The four base fields are deliberately left unrounded at every detail
    /// level (only the new visual/audio numbers inside <c>v</c>/<c>a</c> get rounded), so this node
    /// is byte-identical to the original across the board. <paramref name="isMultiSource"/> gates
    /// the new <c>"src"</c> key the exact same way every other multi-source addition in this view
    /// is gated — a single-source view never gains this key.
    /// </summary>
    public static JsonObject ShotNode(VideoAnalysisShot s, VideoVisualDetail detail, double stillMotionThreshold, bool isMultiSource, bool lookUniform)
    {
        var node = new JsonObject
        {
            ["id"] = s.Id,
            ["startSec"] = s.StartSec,
            ["endSec"] = s.EndSec,
            ["durationSec"] = s.EndSec - s.StartSec
        };

        if (isMultiSource)
            node["src"] = s.SourceIndex;

        // A sub-shot of a long shot (MaxShotSec): "2/3". Absent on every unsplit shot.
        if (s.Part is not null)
            node["part"] = s.Part;

        if (detail == VideoVisualDetail.None)
            return node;

        if (s.Visual is not null)
            node["v"] = VisualNode(s.Visual, detail, stillMotionThreshold, lookUniform);

        if (s.Audio is not null)
            node["a"] = AudioNode(s.Audio, detail);

        if (s.Caption is not null)
            node["c"] = CaptionNode(s.Caption, detail);

        return node;
    }

    /// <summary>
    /// Phase 2's <c>"c"</c> (caption) key — present only at <c>Compact</c>/<c>Full</c> detail (the
    /// caller never calls this at <c>None</c>), same degrade-before-drop discipline Phase 1
    /// established for <c>"v"</c>/<c>"a"</c>. <c>Compact</c> keeps the fields most useful for a
    /// quick keep/cut judgment; <c>Full</c> adds the rest.
    /// </summary>
    public static JsonObject CaptionNode(VideoShotCaption c, VideoVisualDetail detail)
    {
        var node = new JsonObject
        {
            ["summary"] = c.Summary,
            ["scale"] = c.ShotScale,
            ["mood"] = c.Mood,
            // Phase 4: how the shot is graded/finished — a usability signal the story editor
            // should weigh on every take comparison, so it belongs at Compact.
            ["style"] = c.VisualStyle
        };

        if (c.Tags.Count > 0)
            node["tags"] = new JsonArray(c.Tags.Select(t => (JsonNode)t).ToArray());

        // Phase 4: visible technical defects — only present when non-empty, same "absence is
        // never a signal" convention the rest of this view follows.
        if (c.TechnicalIssues.Count > 0)
            node["issues"] = new JsonArray(c.TechnicalIssues.Select(t => (JsonNode)t).ToArray());

        if (detail == VideoVisualDetail.Full)
        {
            if (c.Subjects.Count > 0)
                node["subjects"] = new JsonArray(c.Subjects.Select(t => (JsonNode)t).ToArray());

            node["action"] = c.Action;
            node["setting"] = c.Setting;
            node["cameraAngle"] = c.CameraAngle;

            if (c.OnScreenText.Count > 0)
                node["onScreenText"] = new JsonArray(c.OnScreenText.Select(t => (JsonNode)t).ToArray());

            node["timeOfDay"] = c.TimeOfDay;
            node["lighting"] = c.Lighting;
            node["framing"] = c.Framing;
        }

        return node;
    }

    public static JsonObject VisualNode(VideoAnalysisShotVisual v, VideoVisualDetail detail, double stillMotionThreshold, bool lookUniform)
    {
        var node = new JsonObject
        {
            ["motion"] = Score(v.MotionMean),
            ["move"] = v.CameraMove,
            ["cutIn"] = v.HeadMotion < stillMotionThreshold ? "still" : "moving",
            ["cutOut"] = v.TailMotion < stillMotionThreshold ? "still" : "moving"
        };

        List<VideoAnalysisStillWindow> stillWindowsToShow = detail == VideoVisualDetail.Full
            ? v.StillWindows.ToList()
            : v.StillWindows.OrderByDescending(w => w.EndSec - w.StartSec).Take(1).ToList();
        if (stillWindowsToShow.Count > 0)
        {
            node["still"] = new JsonArray(stillWindowsToShow
                .Select(w => (JsonNode)new JsonObject { ["startSec"] = Round2(w.StartSec), ["endSec"] = Round2(w.EndSec) })
                .ToArray());
        }

        node["bright"] = Score(v.BrightnessMean);
        node["contrast"] = Score(v.ContrastRms);

        List<VideoAnalysisColor> colorsToShow = detail == VideoVisualDetail.Full
            ? v.DominantColors.ToList()
            : v.DominantColors.Take(2).ToList();
        if (colorsToShow.Count > 0)
            node["colors"] = new JsonArray(colorsToShow.Select(c => (JsonNode)c.Hex).ToArray());

        if (v.BestOverlayRegion is not null)
        {
            VideoAnalysisRegion? region = v.Regions.FirstOrDefault(r => r.Name == v.BestOverlayRegion);
            if (region is not null)
            {
                node["safe"] = new JsonObject
                {
                    ["region"] = region.Name,
                    ["fit"] = Score(region.Suitability),
                    ["text"] = region.TextColor
                };
            }
        }

        if (v.DuplicateGroupId is not null)
        {
            node["dup"] = v.DuplicateGroupId;
            node["best"] = v.IsBestTake;
        }

        if (v.KenBurnsCandidate)
            node["kenBurns"] = true;

        // Phase 4 (D4): singleton (LookGroupId null) and uniform (one group covers every analyzed
        // shot — the single-camera-talking-head case) both suppress this key. Exact precedent:
        // DuplicateGroupId == null above.
        if (v.LookGroupId is not null && !lookUniform)
            node["look"] = v.LookGroupId;

        if (detail == VideoVisualDetail.Full)
        {
            node["motionStdDev"] = Score(v.MotionStdDev);
            node["motionPeak"] = Score(v.MotionPeak);
            node["cameraConfidence"] = Score(v.CameraMoveConfidence);

            if (v.Regions.Count > 0)
            {
                node["regions"] = new JsonArray(v.Regions.Select(r => (JsonNode)new JsonObject
                {
                    ["name"] = r.Name,
                    ["luma"] = Score(r.LumaMean),
                    ["clutter"] = Score(r.LumaStdDev),
                    ["motion"] = Score(r.TemporalMotion),
                    ["fit"] = Score(r.Suitability),
                    ["text"] = r.TextColor
                }).ToArray());
            }

            // Phase 4 (D1-D3): only present once a class was actually derived (AnalyzeColorGrading on).
            if (v.ColorTemperatureClass is not null)
            {
                node["temp"] = v.ColorTemperatureClass;
                node["tone"] = v.ToneClass;
                node["sat"] = v.SaturationClass;
                node["black"] = Score(v.BlackPoint);
                node["white"] = Score(v.WhitePoint);
            }

            // Phase 4 (D6): only present when a real letterbox/pillarbox bar was detected.
            if (v.ActiveCrop is not null)
            {
                node["crop"] = new JsonObject
                {
                    ["x"] = Score(v.ActiveCrop.X),
                    ["y"] = Score(v.ActiveCrop.Y),
                    ["w"] = Score(v.ActiveCrop.W),
                    ["h"] = Score(v.ActiveCrop.H)
                };
            }

            // Phase 4 (D7): only present when true — same "-Candidate" precedent as kenBurns above.
            if (v.BacklitCandidate)
                node["backlit"] = true;

            // Phase 4 (§5.4): only present when a real sharpness measurement exists.
            if (v.Sharpness is not null)
                node["sharp"] = Score(v.Sharpness.Value);

            // Phase 4 (D4): rank within the look group, present exactly when "look" is (i.e. never
            // shown for a singleton or under a uniform-look suppression).
            if (v.LookGroupId is not null && !lookUniform && v.LookRank is not null)
                node["lookRank"] = v.LookRank.Value;
        }

        return node;
    }

    public static JsonObject AudioNode(VideoAnalysisShotAudio a, VideoVisualDetail detail)
    {
        var node = new JsonObject
        {
            ["rms"] = (int)Math.Round(a.RmsDbfs),
            ["speech"] = Score(a.SpeechRatio),
            // ALWAYS emitted, including the common "Dialogue" value: the absence of a key must
            // never be a signal in this view (decision #2; see docs/video-editing.md's
            // degrade-before-drop invariant).
            ["char"] = a.AudioCharacterClass ?? "Dialogue"
        };

        if (detail == VideoVisualDetail.Full)
        {
            node["crest"] = (int)Math.Round(a.CrestFactorDb);
            node["floor"] = (int)Math.Round(a.NoiseFloorDbfs);
            node["steady"] = Score(a.LevelStability);
            node["charFit"] = Score(a.AudioCharacterConfidence);
        }

        return node;
    }

    /// <summary>
    /// Phase 4 (D4) — dereferences each shot's opaque <c>"look"</c> id to a few descriptive words.
    /// Placement here (inside the same <c>detail != None</c> block as <c>duplicateGroups</c>) is
    /// the whole degrade-before-drop compliance story for this addition and must not move: it
    /// vanishes at <c>None</c> exactly like <c>pacing</c>/<c>duplicateGroups</c>/<c>placements</c>.
    /// </summary>
    public static JsonArray LookGroupsNode(IReadOnlyList<VideoAnalysisLookGroup> groups, int max) =>
        new(groups.Take(Math.Max(0, max)).Select(g =>
        {
            var node = new JsonObject
            {
                ["id"] = g.Id,
                ["shotIds"] = new JsonArray(g.ShotIds.Select(id => (JsonNode)id).ToArray()),
                ["repShotId"] = g.RepresentativeShotId,
                ["cohesion"] = Score(g.Cohesion)
            };
            if (g.ColorTemperatureClass is not null)
                node["temp"] = g.ColorTemperatureClass;
            if (g.ToneClass is not null)
                node["tone"] = g.ToneClass;
            if (g.SaturationClass is not null)
                node["sat"] = g.SaturationClass;
            return (JsonNode)node;
        }).ToArray());

    /// <summary>
    /// Phase 3's <c>view.placements</c> — deliberately small/budget-friendly (no rect, no anchor
    /// kind): a downstream motion-graphics planner only needs "which candidate ids exist, WHEN
    /// each one sits on the source timeline, how good is each, is it a light- or dark-text
    /// region", never the geometry that <c>VideoCompileStepExecutor</c> alone resolves from the
    /// full artifact.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>startSec</c>/<c>endSec</c> (named to match <see cref="SegmentNode"/>'s existing
    /// transcript-segment convention, and rounded like every other Phase 1+ number in this view)
    /// are NOT a loosening of the no-timestamp rule: that rule governs model OUTPUT only —
    /// <c>MotionGraphicsPlanOutput</c> still has no time-bearing property at all, and
    /// <c>VideoCompileStepExecutor</c> still resolves an overlay's real window from the full
    /// artifact's unrounded <see cref="VideoAnalysisPlacement.StartSec"/>/<c>EndSec</c>, never
    /// from anything shown here. Transcript segments already expose the same two fields as input
    /// to <c>VideoStoryEditor</c>.
    /// </para>
    /// <para>
    /// Without them the view was genuinely undecidable: <c>MaxTimeSlicesPerRegion</c> splits one
    /// long shot's region into several candidate sub-windows, so several placements on a single
    /// static shot (a talking head, say) serialized byte-identically except for their id — the
    /// planner had literally no information on which to pick one over another and defaulted to
    /// the first of each identical run. The time window is the only thing that distinguishes
    /// them, and it is also what lets the planner match an overlay to the transcript segment
    /// (same <c>startSec</c>/<c>endSec</c> units, same source timeline) whose content it is
    /// supposed to support.
    /// </para>
    /// </remarks>
    public static JsonArray PlacementsNode(IReadOnlyList<VideoAnalysisPlacement> placements, bool isMultiSource) =>
        new(placements.Select(p =>
        {
            var node = new JsonObject
            {
                ["id"] = p.Id,
                ["shotId"] = p.ShotId,
                ["region"] = p.Region,
                ["startSec"] = Round2(p.StartSec),
                ["endSec"] = Round2(p.EndSec),
                ["fit"] = Score(p.Suitability),
                ["text"] = p.TextColor
            };
            if (isMultiSource)
                node["src"] = p.SourceIndex;
            return (JsonNode)node;
        }).ToArray());

    /// <summary>
    /// Tracked screen inserts' <c>view.insertRegions</c> — deliberately QUALITATIVE: an opaque id,
    /// the owning shot, the source-timeline window (input-only, same precedent/rounding as
    /// <see cref="PlacementsNode"/>'s <c>startSec</c>/<c>endSec</c>), bucketed confidence/size/
    /// motion words, and a rounded aspect hint for shaping the rendered content. The per-frame
    /// corner tracking data — the actual numbers — is NEVER shown here: it lives only in the full
    /// artifact, where <c>VideoCompileStepExecutor</c> alone resolves a chosen id back to it.
    /// The same discipline covers the non-planar addition: the plate's measured curvature reaches
    /// the agent as the single word <c>surface: "Flat" | "Curved"</c> — enough for it to render
    /// content that suits a bent screen, and structurally incapable of being a geometry the agent
    /// could dictate. The bow numbers and refined corners never leave the artifact.
    /// </summary>
    /// <summary>
    /// Curvature at or above which <c>view.insertRegions[].surface</c> reads "Curved". Purely a
    /// VIEW wording threshold — the compile step makes its own planar-vs-mesh decision from
    /// <c>VideoCompileStepConfig.MinInsertCurvature</c>, and the two are deliberately independent:
    /// what the agent is told about the shot must not silently change when a compile knob moves.
    /// </summary>
    public const double CurvedSurfaceViewThreshold = 0.01;

    public static JsonArray InsertRegionsNode(IReadOnlyList<VideoInsertRegionTrack> regions, bool isMultiSource) =>
        new(regions.Select(r =>
        {
            var node = new JsonObject
            {
                ["id"] = r.Id,
                ["shotId"] = r.ShotId,
                ["startSec"] = Round2(r.StartSec),
                ["endSec"] = Round2(r.EndSec),
                ["conf"] = r.Confidence >= 0.75 ? "high" : r.Confidence >= 0.5 ? "medium" : "low",
                ["size"] = r.MeanAreaRatio >= 0.15 ? "large" : r.MeanAreaRatio >= 0.04 ? "medium" : "small",
                ["motion"] = r.MotionClass,
                ["aspect"] = Round2(r.MeanAspectRatio),
                ["color"] = r.ColorName,
                ["surface"] = r.MeanCurvature >= CurvedSurfaceViewThreshold ? "Curved" : "Flat"
            };
            // Feature-tracked objects say what they are; chroma plates stay byte-identical.
            if (r.Method == "feature")
            {
                node["kind"] = "object";
                node["label"] = r.Label;
                node.Remove("color");
                node.Remove("surface");
            }
            if (isMultiSource)
                node["src"] = r.SourceIndex;
            return (JsonNode)node;
        }).ToArray());

    /// <summary>
    /// <c>view.segmentationTracks</c> — one entry per stored mask, QUALITATIVE by construction: an
    /// opaque <c>g{n}</c> id, the sanitized prompt the model received, and two words describing size and
    /// continuity. No mask key, no hash, no per-frame boxes, no timings: an agent choosing ids cannot
    /// learn anything actionable about the mask, and the compile step resolves the id itself.
    /// </summary>
    public static JsonArray SegmentationTracksNode(IReadOnlyList<VideoSegmentationTrack> tracks) =>
        new(tracks.Select(t => (JsonNode)new JsonObject
        {
            ["id"] = t.Id,
            ["prompt"] = t.Prompt,
            ["src"] = t.SourceIndex,
            ["size"] = t.Coverage >= 0.15 ? "large" : t.Coverage >= 0.04 ? "medium" : "small",
            ["continuity"] = (t.Facts?.EmptyFrames ?? 0) switch
            {
                0 => "steady",
                var empty when t.FrameCount > 0 && empty * 2 >= t.FrameCount => "mostly missing",
                _ => "gaps"
            },
            ["conf"] = t.Confidence >= 0.75 ? "high" : t.Confidence >= 0.5 ? "medium" : "low"
        }).ToArray());

    /// <summary>Seconds rounded to 2dp — used only for the new Phase 1 visual/pacing numbers.</summary>
    public static double Round2(double seconds) => Math.Round(seconds, 2);

    /// <summary>A 0..1 score rounded to a 0..100 integer — used only for the new Phase 1 visual/pacing numbers.</summary>
    public static int Score(double value01) => (int)Math.Round(Math.Clamp(value01, 0, 1) * 100);
}
