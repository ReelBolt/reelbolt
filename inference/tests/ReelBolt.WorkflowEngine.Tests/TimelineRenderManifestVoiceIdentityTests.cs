using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The producer half of the seed-by-id fix: the manifest a <see cref="TimelineRenderStepExecutor"/>
/// writes must carry each audio item's own project-file id, so a voice line can seed from it.
/// </summary>
public class TimelineRenderManifestVoiceIdentityTests
{
    private static readonly Guid ProjectId = Guid.Parse("b5b5b5b5-0000-4000-8000-0000000000b5");
    private static readonly Guid VideoFile = Guid.Parse("b5b5b5b5-0000-4000-8000-0000000000c1");
    private static readonly Guid VoiceFile = Guid.Parse("b5b5b5b5-0000-4000-8000-0000000000c2");

    [Fact]
    public void The_render_manifest_carries_a_voice_items_own_project_file_id()
    {
        AssetRef videoRef = new(AssetRefKind.ProjectFile, ProjectFileId: VideoFile);
        AssetRef voiceRef = new(AssetRefKind.ProjectFile, ProjectFileId: VoiceFile);
        EditTimeline document = new(
            Guid.NewGuid(), ProjectId, "My edit",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [
                new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                    [new MediaClip(Guid.NewGuid(), "cut", 0, 120, videoRef)]),
                new Track(Guid.NewGuid(), TrackKind.Audio, "Voice", null, 64, false, true, false, false, null,
                    [new MediaClip(Guid.NewGuid(), "line-1", 10, 50, voiceRef)])
            ],
            [], null, null);

        TimelineManifest manifest = TimelineRenderStepExecutor.BuildManifest(
            document,
            new TimelineRenderResult(
                "out.mp4",
                new ResolvedRenderTarget(320, 180, new Rational(30, 1), 48000, true, "libx264", "medium", 20, 192, "mp4", TimelineRenderPreset.Master),
                new RenderPlan(0, 120, [], [], []),
                [], null, false, []),
            new Dictionary<AssetRef, LocalAsset>
            {
                [videoRef] = new("/v.mp4", "f", Probe(2, 640, 360)),
                [voiceRef] = new("/line-1.wav", "g", Probe(2, 0, 0))
            },
            new Dictionary<AssetRef, string>
            {
                [videoRef] = "projects/p/v.mp4",
                [voiceRef] = "projects/p/line-1.wav"
            },
            "out.mp4", ProjectId, Guid.NewGuid(), 30);

        TimelineTrack voiceTrack = manifest.Tracks!.Single(t => t.Name == "Voice");
        TimelineItem item = voiceTrack.Items!.Single();
        item.ProjectFileId.Should().Be(VoiceFile);
        manifest.Sources!.Single(s => s.StorageKey == "projects/p/line-1.wav").ProjectFileId.Should().Be(VoiceFile);
    }

    private static MediaProbeResult Probe(double durationSec, int width, int height) =>
        new(durationSec, 30, 1, width, height, width > 0 ? "h264" : null, "pcm_s16le", 48000);
}
