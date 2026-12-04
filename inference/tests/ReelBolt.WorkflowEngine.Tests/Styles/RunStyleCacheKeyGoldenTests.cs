using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Styles;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Styles;

/// <summary>
/// Golden step-cache keys recorded on the code BEFORE the output-resolution choice existed: a run
/// without a resolution must keep exactly these keys (no cache invalidation for existing runs).
/// The key also carries the VideoCompile AlgorithmRevision (DeterministicStepRevisions), so these
/// are re-recorded whenever that revision or StepCacheKeyInputs.SchemaVersion is bumped (last: the
/// run-brief-* revision tags of VideoCompile and VideoAnalyze, schema still v9; before that the
/// T-024 remediation took the schema to v9 and VideoAnalyze to +mask-scope-key-5; before that the
/// mask-gap-check-2 bump on VideoAnalyze and VideoCompile, so 2026-10-19.whole-shots-target-length-27
/// +prompted-region-effects-1+reframe-knots-28+mask-gap-check-2 and
/// 2026-10-17.insert-smoothing-content-sub-shots-6+prompted-region-effects-1+mask-gap-check-2; before
/// that, schema v8 with the prompted-region-effects VideoSegmentation fingerprint line, then the merged
/// (train re-pin for sentence-cuts-1+speech-node-1+motion-reason-1: without +motion-reason-1 the keys were the previous pins) (re-recorded on purpose for word-source-index-1 and speech-node-1, S48) VideoCompile revision 2026-10-19.whole-shots-target-length-27+prompted-region-effects-1
/// +reframe-knots-28, then the P1 and P2 compile revisions, merged P0+P1+P2; the new null config
/// members alone leave the keys unchanged).
/// </summary>
public class RunStyleCacheKeyGoldenTests
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static List<WorkflowStep> Steps() =>
    [
        new WorkflowStep { StepOrder = 1, StepType = StepType.VideoAnalyze },
        new WorkflowStep
        {
            StepOrder = 2,
            StepType = StepType.VideoCompile,
            VideoCompileConfigJson = JsonSerializer.Serialize(
                new VideoCompileStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 1),
                ConfigJson)
        }
    ];

    private static string Key(WorkflowExecution execution) =>
        new StepCacheKeyBuilder().Build(new StepCacheKeyInputs
        {
            ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            StepType = StepType.VideoCompile,
            AgentType = AgentType.VideoStoryEditor,
            AgentDefinitionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AgentInputContextMode = AgentInputContextMode.PreviousStepOnly,
            VideoCompileConfigJson = "{\"version\":1}",
            MaxIterations = 0,
            ResolvedInput = "in",
            ProjectFileFingerprint = "fp",
            ResolvedProviderFingerprint = "prov",
            UpstreamDigest = "up",
            RunStyle = RunStyleOverrides.CacheKeyComponent(execution, Steps())
        });

    private static WorkflowExecution Styled() => new()
    {
        StyleConfigJson = StyleJson.Serialize(new RunStyleSnapshot("s", null, null, new StyleConfig(Pacing: StylePacing.Fast)))
    };

    [Fact]
    public void A_run_with_no_style_format_or_resolution_keeps_its_recorded_key()
    {
        // Re-recorded on purpose in lane 3e: DeterministicStepRevisions.For(VideoCompile) gained +voiceover-speech-guard-1 (SchemaVersion unchanged; the key framing did not change).
        // Re-recorded on purpose again for +stream-copy-reencode-1: the VideoCompile revision moved, SchemaVersion v9 and the key framing did not.
        // And again for +vfr-sync-1.
        // And again for +follow-subject-1+reframe-visible-anchor-1 (VideoCompile revision tag only; these inputs carry no step config).
        // And again when StepCacheKeyInputs.SchemaVersion went v9 -> v10 (the audio-cleanup provider-fingerprint line): the schema version string is part of the hashed key. Recorded with both changes after the merge.
        // And again for +canvas-overlays-1 (VideoCompile revision tag only; docs/design/graphics-see-and-size.md). Prefix as the failure printed it.
        // And again for +region-mask-crop-geometry-1 (VideoCompile revision tag only).
        // And again when it went v10 -> v11 (the video-enhance VideoUpscale and FrameInterpolation provider-fingerprint lines): the version string moved and the resolved-provider fingerprint gained the new capability lines. Recorded after merging master.
        // And again for SchemaVersion v12 (the VideoOutpaint fingerprint line: the version string moved and the resolved-provider fingerprint gained one more capability line).
        // And again for +sentence-cuts-1 (VideoCompile revision tag only; S46: cuts land on sentence boundaries, so cached compiles must miss).
        // Re-pinned for the combined revision tags of the end-on-sentence and word-timings branches (+sentence-end-snap-1, +word-timings-1, +speech-units-1+snap-cuts-1).
        // Re-pinned on purpose for +length-at-units-2 (VideoCompile, S57: the target-length fit ends spans on speech-unit boundaries) on top of the S56 combined tags: a363b892... before.
        // Re-pinned on purpose for +end-snap-reach-1 (VideoCompile, S57: the end snap moves forward only within 0.30 s and never into another span's footage): 5fa7d302... before.
        // Re-pinned on purpose for +inverted-span-2 (VideoCompile: a Keep span whose end id comes before its start id plays the range covering both ids): 9a5415e6... before.
        // Re-pinned on purpose for +length-fill-1 (VideoCompile): the length fit grows a short cut by whole units inside the kept footage; only the revision tag moved.
        Key(new WorkflowExecution()).Should().StartWith("b77ff22f232c809baad971447e539c40dc9e897a3744e71b").And.HaveLength(64);
    }

    [Fact]
    public void A_styled_run_without_a_resolution_keeps_its_recorded_component_and_key()
    {
        RunStyleOverrides.CacheKeyComponent(Styled(), Steps()).Should().Be("style=17:{\"pacing\":\"Fast\"}|format=-|target=-");
        // Re-recorded on purpose in lane 3e: DeterministicStepRevisions.For(VideoCompile) gained +voiceover-speech-guard-1 (SchemaVersion unchanged; the key framing did not change).
        // Re-recorded on purpose again for +stream-copy-reencode-1: the VideoCompile revision moved, SchemaVersion v9 and the key framing did not.
        // And again for +vfr-sync-1.
        // And again for +follow-subject-1+reframe-visible-anchor-1 (VideoCompile revision tag only; these inputs carry no step config).
        // And again for SchemaVersion v10 (same reason as above: only the version string moved).
        // And again for +canvas-overlays-1 (VideoCompile revision tag only).
        // And again for +region-mask-crop-geometry-1 (VideoCompile revision tag only).
        // And again for SchemaVersion v11 (same reason).
        // And again for SchemaVersion v12 (the VideoOutpaint fingerprint line; only the version string moved).
        // And again for +sentence-cuts-1 (VideoCompile revision tag only; S46: cuts land on sentence boundaries, so cached compiles must miss).
        // Re-pinned on purpose for +length-at-units-2 (VideoCompile, S57: the target-length fit ends spans on speech-unit boundaries) on top of the S56 combined tags: deb97edc... before.
        // Re-pinned on purpose for +end-snap-reach-1 (VideoCompile, S57: the end snap moves forward only within 0.30 s and never into another span's footage): 7a301072... before.
        // Re-pinned on purpose for +inverted-span-2 (VideoCompile: a Keep span whose end id comes before its start id plays the range covering both ids): e0ce4f3b... before.
        // Re-pinned on purpose for +length-fill-1 (VideoCompile): the length fit grows a short cut by whole units inside the kept footage; only the revision tag moved.
        Key(Styled()).Should().StartWith("7af2aaeca4882d803da199e17c4b84239334fa70a19ef9d").And.HaveLength(64);
    }

}
