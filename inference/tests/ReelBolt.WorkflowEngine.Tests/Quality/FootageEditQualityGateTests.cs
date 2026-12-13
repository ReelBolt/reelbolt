using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Tests.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The scored footage-edit quality gate (docs/video-editing.md "Footage edit quality gate"): a synthetic single-speaker recording
/// goes through the view/outline and the compile, and the scores are asserted against thresholds. No paid calls, no ffmpeg.
/// </summary>
public partial class RunTimelinePlannerTests
{
    private const double GateOutlineCoveragePct = 95;
    private const double GateKeepEverythingDroppedSpeechMaxPct = 5;


    private static List<VideoAnalysisRenderEvent> GateOfferedEvents(SyntheticTalkingHead head) =>
        SfxWorthyEvents.Select(head.Events.ToList(), _ => head.DurationSec);



    [Fact]
    public async Task Gate_real_analyze_step_offers_no_beat_with_default_sfx_settings()
    {
        // The real VideoAnalyze executor with a stub detector: 100+ audio beats and two real moments.
        List<VideoEvent> events = [.. Enumerable.Range(0, 110).Select(i => new VideoEvent(VideoEventType.Beat, 3 + i * 8, null, null, 0.5, VideoEventOrigin.Audio, 0.9))];
        events.Add(VideoAnalyzeEventsTests.Ev(VideoEventType.Hit, 90, 0.9));
        events.Add(VideoAnalyzeEventsTests.Ev(VideoEventType.Appear, 400, 0.8));
        var detector = new VideoAnalyzeEventsTests.StubDetector(_ => VideoAnalyzeEventsTests.Set(0, [.. events]));

        VideoAnalyzeEventsTests.Run run = await VideoAnalyzeEventsTests.RunAsync(
            detector, c => c with { AnalyzeEvents = true, OfferSfxClips = true });

        run.Result.Status.Should().Be(StepStatus.Completed, because: run.Result.ErrorDetails ?? run.Result.Output);
        JsonArray viewEvents = run.View["events"]!.AsArray();
        viewEvents.Should().NotBeEmpty();
        viewEvents.Should().HaveCountLessThan(20, "110 beats exist and none is offered");
        viewEvents.Select(e => e!["type"]!.GetValue<string>()).Should().NotContain(t => t.Equals("beat", StringComparison.OrdinalIgnoreCase));
    }





    [Fact]
    public void Gate_peak_helper_measures_dbfs()
    {
        FootageEditQuality.PeakDb([0.5f, -1.0f, 0.25f]).Should().BeApproximately(0.0, 1e-9);
        FootageEditQuality.PeakDb([0.1f, -0.05f]).Should().BeApproximately(-20.0, 0.01);
        FootageEditQuality.PeakDb([]).Should().Be(double.NegativeInfinity);
        FootageEditQuality.PeakDb([0f, 0f]).Should().Be(double.NegativeInfinity);
    }

    /// <summary>Opt-in: prints the same scores for a real analysis (an2.json) and cut list (edl3.json) in FOOTAGE_EDIT_FIXTURE_DIR.</summary>
    [SkippableLocalFixture]
    public void Gate_local_real_fixture_prints_scores()
    {
        string? dir = Environment.GetEnvironmentVariable("FOOTAGE_EDIT_FIXTURE_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "an2.json")) || !File.Exists(Path.Combine(dir, "edl3.json")))
            return;

        JsonSerializerOptions options = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        VideoAnalysisArtifact artifact = JsonSerializer.Deserialize<VideoAnalysisArtifact>(File.ReadAllText(Path.Combine(dir, "an2.json")), options)!;
        JsonNode edl = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "edl3.json")))!;
        JsonArray segments = (edl["segments"] ?? edl["spans"])!.AsArray();
        var spans = segments.Select(s => (
            Start: (s!["requestedStartSec"] ?? s["startSec"])!.GetValue<double>(),
            End: (s["requestedEndSec"] ?? s["endSec"])!.GetValue<double>())).ToList();
        var tokens = (artifact.Words.Count > 0
            ? artifact.Words.Select(w => (w.StartSec, w.EndSec))
            : artifact.Segments.Select(s => (s.StartSec, s.EndSec))).ToList();

        Console.WriteLine($"[real fixture] spans {spans.Count}, tokens {tokens.Count}");
        Console.WriteLine($"[real fixture] cutsInsideWords {FootageEditQuality.CutsInsideWords(spans, tokens)}");
        Console.WriteLine($"[real fixture] droppedSpeechPct {FootageEditQuality.DroppedSpeechPct(spans, tokens):0.0}");
        Console.WriteLine($"[real fixture] lastKeptSourceSec {spans.Max(s => s.End):0.0}, lastSpeechSourceSec {tokens.Max(t => t.Item2):0.0}");
        List<VideoAnalysisRenderEvent> all = (artifact.Events ?? []).ToList();
        List<VideoAnalysisRenderEvent> offered = SfxWorthyEvents.Select(all, _ => artifact.Media.DurationSec);
        Console.WriteLine($"[real fixture] events {all.Count} (beats {all.Count(e => e.Type == nameof(VideoEventType.Beat))}), sfx offers {offered.Count} (beats {offered.Count(e => e.Type == nameof(VideoEventType.Beat))})");
    }

    /// <summary>Opt-in: the reserved view for a real analysis (an2.json): numbers printed, coverage and reachability asserted.</summary>
    [SkippableLocalFixture]
    public void Gate_local_real_fixture_reserved_view()
    {
        string? dir = Environment.GetEnvironmentVariable("FOOTAGE_EDIT_FIXTURE_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "an2.json")))
            return;

        JsonSerializerOptions options = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        VideoAnalysisArtifact artifact = JsonSerializer.Deserialize<VideoAnalysisArtifact>(File.ReadAllText(Path.Combine(dir, "an2.json")), options)!;
        VideoAnalyzeStepConfig config = new VideoAnalyzeStepConfig(1, new VideoSourceRef(VideoSourceKind.PreviousStepOutput)) with { Outline = true, OfferSfxClips = true };

        int baseChars = VideoAnalyzeStepExecutor.BuildView(artifact, [], VideoVisualDetail.None, config, false, true, new HashSet<string>())
            .ToJsonString().Length;
        int reserved = VideoSpeechOutlineView.ReservedChars(artifact);
        int effective = Math.Max(config.MaxOutputChars, baseChars + reserved + VideoAnalyzeStepExecutor.ReservedItemRoomChars);
        int totalIds = artifact.Shots.Count + artifact.SilenceSpans.Count + artifact.Segments.Count;
        JsonArray phrases = VideoSpeechOutline.PhraseList(artifact);

        JsonObject view = new() { ["shots"] = new JsonArray(), ["silences"] = new JsonArray(), ["segments"] = new JsonArray() };
        JsonObject meta = new() { ["droppedItems"] = 1, ["effectiveMaxOutputChars"] = effective };
        VideoSpeechOutlineView.Apply(view, meta, artifact, config).Should().NotBeNull();

        Console.WriteLine($"[real fixture] sfx candidates {artifact.SfxCandidates?.Count ?? 0}, total ids {totalIds}, phrases {phrases.Count} ({phrases.ToJsonString().Length} chars)");
        Console.WriteLine($"[real fixture] base view {baseChars} chars, reserved outline {reserved}, effective budget {effective} (default {config.MaxOutputChars}), offeredIdCount {meta["offeredIdCount"]}");
        meta["offeredCoverage"]!["lastSec"]!.GetValue<double>().Should().BeGreaterThanOrEqualTo(artifact.Media.DurationSec * 0.95);
        meta["offeredIdCount"]!.GetValue<int>().Should().Be(totalIds);
    }

    private static double SourceToOutput(double sourceSec, IReadOnlyList<(double Start, double End)> spans)
    {
        double at = 0;
        foreach ((double start, double end) in spans)
        {
            if (sourceSec >= start && sourceSec <= end)
                return at + (sourceSec - start);
            at += end - start;
        }

        return double.NaN;
    }

    private static double OutputToSource(double outputSec, IReadOnlyList<(double Start, double End)> spans)
    {
        double at = 0;
        foreach ((double start, double end) in spans)
        {
            if (outputSec >= at && outputSec < at + (end - start))
                return start + (outputSec - at);
            at += end - start;
        }

        return double.NaN;
    }

    /// <summary>A fact that runs always and does nothing unless the local fixture directory is set.</summary>
    private sealed class SkippableLocalFixtureAttribute : FactAttribute
    {
        public SkippableLocalFixtureAttribute()
        {
            string? dir = Environment.GetEnvironmentVariable("FOOTAGE_EDIT_FIXTURE_DIR");
            if (string.IsNullOrWhiteSpace(dir) || !File.Exists(Path.Combine(dir, "an2.json")))
                Skip = "Local fixture not available: set FOOTAGE_EDIT_FIXTURE_DIR to a directory with an2.json (and edl3.json for the score test).";
        }
    }
}
