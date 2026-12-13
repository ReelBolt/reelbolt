using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Analysis artifacts and story-decision / voiceover outputs the run-timeline tests plan from.</summary>
internal static class ReelFixtures
{
    internal const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    internal const int VoiceoverStepOrder = 3;

    public static VideoAnalysisArtifact SingleSourceArtifact(double durationSec, int width = 1920, int height = 1080) =>
        Artifact((0, new VideoAnalysisMedia(durationSec, 30, 1, width, height), "s0"));

    /// <summary>Clip 0: 4 s · clip 1: 3 s, both 1920x1080 — one whole-clip shot each.</summary>
    public static VideoAnalysisArtifact TwoSourceArtifact() => Artifact(
        (0, new VideoAnalysisMedia(4, 30, 1, 1920, 1080), "s0"),
        (1, new VideoAnalysisMedia(3, 30, 1, 1920, 1080), "s1"));

    public static VideoAnalysisArtifact Artifact(params (int Source, VideoAnalysisMedia Media, string ShotId)[] sources) => new(
        Version: 2,
        Media: sources[0].Media,
        Shots: sources.Select(s => new VideoAnalysisShot(s.ShotId, 0.0, s.Media.DurationSec, SourceIndex: s.Source)).ToList(),
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: sources.Select(s => s.ShotId).ToList(),
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: sources.Select(s => new VideoAnalysisSourceInfo(s.Source, SourceKey(s.Source), s.Media)).ToList());

    /// <summary>One source with consecutive shots of the given lengths (ids s0, s1, …).</summary>
    public static VideoAnalysisArtifact ShotsArtifact(params double[] shotLengths)
    {
        double total = shotLengths.Sum();
        var media = new VideoAnalysisMedia(total, 30, 1, 1920, 1080);
        var shots = new List<VideoAnalysisShot>();
        double t = 0;
        for (int i = 0; i < shotLengths.Length; i++)
        {
            shots.Add(new VideoAnalysisShot($"s{i}", t, t + shotLengths[i]));
            t += shotLengths[i];
        }

        return new VideoAnalysisArtifact(
            Version: 2, Media: media, Shots: shots, SilenceSpans: [], Segments: [], Words: [],
            OfferedIds: shots.Select(s => s.Id).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, SourceKey(0), media)]);
    }

    public static string SourceKey(int index) => $"projects/p/userFiles/clip-{index}.mp4";

    public static string DecisionJson(params string[] shotIds) => JsonSerializer.Serialize(new
    {
        keep = shotIds.Select(id => new { fromId = id, toId = id, reason = "keep" }),
        editRationale = "test",
        suggestedTitle = "Test"
    });

    public static string VoiceoverJson(params (string Id, double StartSec, double DurationSec, string? AnchorId, string Text)[] lines) =>
        JsonSerializer.Serialize(new
        {
            view = new
            {
                lines = lines.Select(l => new Dictionary<string, object?>
                {
                    ["id"] = l.Id,
                    ["startSec"] = l.StartSec,
                    ["status"] = "ok",
                    ["durationSec"] = l.DurationSec,
                    ["storageKey"] = $"projects/p/agentFiles/voiceover/lines/{l.Id}.wav",
                    ["text"] = l.Text,
                    ["anchorId"] = l.AnchorId
                }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value))
            }
        });
}
