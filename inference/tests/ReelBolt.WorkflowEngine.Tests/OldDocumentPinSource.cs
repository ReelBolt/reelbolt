#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>An old document (none of the parity fields) and the text the planner and the mixer produce for it: pinned at 68f5835bd.</summary>
public static class OldDocumentPinSource
{
    public static string Build()
    {
        AssetRef a = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
        AssetRef b = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [a] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
            [b] = new LocalAsset("/tmp/b.mp4", "b|200", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
        };
        Keyframed<double> gain = new(0, [new Keyframe<double>(0, 0, InterpKind.Linear), new Keyframe<double>(30, -6, InterpKind.Linear)]);
        Track dialogue = new(Guid.Parse("11111111-0000-4000-8000-000000000001"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
        [
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333331"), "o", 0, 60, a, 0, 1.0, true, null, null),
            new Transition(Guid.Parse("44444444-4444-4444-8444-444444444444"), "x", 60, 90, "fade"),
            new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333332"), "i", 90, 150, b, 60, 1.0, true, null, gain)
        ]);
        Track music = new(Guid.Parse("11111111-0000-4000-8000-000000000002"), TrackKind.Audio, "M", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333333"), "m", 0, 150, a, 0, 1.0, true, null, null)],
            GainDb: new Keyframed<double>(-9), Pan: -0.25);
        EditTimelineSettings settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        EditTimeline doc = new(Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.Parse("55555555-5555-4555-8555-555555555555"), "old", settings, [dialogue, music], []);
        RenderPlan plan = SegmentPlanner.Plan(doc, null);
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(doc.Id, Preset: TimelineRenderPreset.Master), settings);
        IReadOnlyList<string> args = AudioMixBuilder.BuildMixArgs(plan, target, assets, "/scratch/mix.wav", 1, doc.Tracks, doc.Buses);
        string spans = string.Join(";", plan.AudioClips.Select(c => $"{c.TrackIndex}:{c.StartFrame}-{c.EndFrame}@{c.SourceInFrames}"));
        string fades = string.Join(";", plan.AudioClips.Select(c => $"{c.FadeIn?.StartFrame}-{c.FadeIn?.EndFrame}/{c.FadeOut?.StartFrame}-{c.FadeOut?.EndFrame}"));
        return spans + "\n" + fades + "\n" + args[args.ToList().IndexOf("-filter_complex") + 1];
    }
}
