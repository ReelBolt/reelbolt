using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Tracking;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

/// <summary>
/// The engine binary must compute exactly what the hosted analysis computes for the same source and
/// seed. These tests run the hosted code directly and compare it, byte for byte, with the
/// <c>analysis.run</c> answer.
/// </summary>
public sealed class SeededPassParityTests
{
    private static async Task<RpcHarness> Initialized(int budgetSeconds = 240)
    {
        var harness = new RpcHarness(budgetSeconds: budgetSeconds);
        var response = await harness.CallAsync(0, "initialize", RpcHarness.InitializeParams());
        response["result"].Should().NotBeNull();
        return harness;
    }

    private static (VideoEditingOptions Options, IVideoToolRunner Runner, FfprobeMediaProbe Probe) Hosted()
    {
        var options = new VideoEditingOptions
        {
            ScratchPath = RpcFixtures.NewScratchRoot(),
            FfmpegThreads = 2,
            MaxConcurrentJobs = 1,
            DerivativeMaxConcurrentJobs = 1,
        };
        var runner = new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance);
        return (options, runner, new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance));
    }

    private static string LinkInto(VideoScratchSpace scratch, string path)
    {
        string link = scratch.GetPath("source" + Path.GetExtension(path));
        File.CreateSymbolicLink(link, Path.GetFullPath(path));
        return link;
    }

    [FfmpegUnixFact]
    public async Task The_chroma_pass_matches_the_hosted_call_for_the_same_source_and_seed()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakePlateClip("plate.mp4", 2);
        var options = new JsonObject
        {
            ["chroma"] = new JsonObject { ["color"] = "green", ["maxSampleFrames"] = 400 },
        };

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = clip,
            ["passes"] = new JsonArray("chroma"),
            ["options"] = options.DeepClone(),
        });
        var rpc = response["result"]!["passes"]!["chroma"]!;
        rpc["ok"]!.GetValue<bool>().Should().BeTrue(rpc.ToJsonString());

        (VideoEditingOptions editing, IVideoToolRunner runner, FfprobeMediaProbe probe) = Hosted();
        var probed = await probe.ProbeAsync(clip, CancellationToken.None);
        using var scratch = VideoScratchSpace.Create(editing, Guid.NewGuid(), Guid.NewGuid());
        string link = LinkInto(scratch, clip);
        var workspace = LocalMediaWorkspace.Create(scratch, runner);
        var sampler = new FfmpegFrameGridSampler(runner, editing, NullLogger<FfmpegFrameGridSampler>.Instance);
        string virtualPath = LocalMediaWorkspace.VirtualPathOf(link, scratch.DirectoryPath);
        var hostedOptions = new ChromaInsertRegionOptions(ColorName: "green", MaxSampleFrames: 400);
        var hosted = await ChromaInsertRegions.RunAsync(
            probed,
            hostedOptions,
            plan => sampler.SampleAsync(
                workspace, virtualPath, plan.SampleFps, plan.GridWidth, plan.GridHeight, probed.DurationSec, plan.MaxSampleFrames,
                GridChroma.FullChroma, CancellationToken.None),
            CancellationToken.None);

        rpc["result"]!["regions"]!.ToJsonString()
            .Should().Be(JsonSerializer.SerializeToNode(hosted, JsonSerializerOptions.Web)!.ToJsonString());
    }

    [FfmpegUnixFact]
    public async Task The_feature_pass_matches_the_hosted_tracker_for_the_same_source_and_seed()
    {
        await using var harness = await Initialized();
        var clip = RpcFixtures.MakeStaticClip("static.mp4", 2);
        var region = new VideoInsertSurfaceQuad(0.2, 0.2, 0.6, 0.2, 0.2, 0.6, 0.6, 0.6);
        var options = new JsonObject
        {
            ["feature"] = new JsonObject
            {
                ["seeds"] = new JsonArray(new JsonObject
                {
                    ["label"] = "licence plate",
                    ["atSec"] = 0.5,
                    ["region"] = new JsonObject
                    {
                        ["x0"] = region.X0,
                        ["y0"] = region.Y0,
                        ["x1"] = region.X1,
                        ["y1"] = region.Y1,
                        ["x2"] = region.X2,
                        ["y2"] = region.Y2,
                        ["x3"] = region.X3,
                        ["y3"] = region.Y3,
                    },
                }),
                ["sampleFps"] = 10,
                ["maxSide"] = 480,
            },
        };

        var response = await harness.CallAsync(1, "analysis.run", new JsonObject
        {
            ["path"] = clip,
            ["passes"] = new JsonArray("feature"),
            ["options"] = options.DeepClone(),
        });
        var rpc = response["result"]!["passes"]!["feature"]!;
        rpc["ok"]!.GetValue<bool>().Should().BeTrue(rpc.ToJsonString());

        (VideoEditingOptions editing, IVideoToolRunner runner, FfprobeMediaProbe probe) = Hosted();
        var probed = await probe.ProbeAsync(clip, CancellationToken.None);
        using var scratch = VideoScratchSpace.Create(editing, Guid.NewGuid(), Guid.NewGuid());
        string link = LinkInto(scratch, clip);
        var service = new ObjectTrackingService(
            new FfmpegFrameGridSampler(runner, editing, NullLogger<FfmpegFrameGridSampler>.Instance),
            new FfmpegKeyframeExtractor(runner, editing, NullLogger<FfmpegKeyframeExtractor>.Instance),
            NullLogger<ObjectTrackingService>.Instance);
        var config = new VideoAnalyzeStepConfig(
            1,
            new VideoSourceRef(VideoSourceKind.ProjectFile),
            TrackObjects: [new ObjectTrackTarget("licence plate", 0.5, region, ObjectTrackMethod.Feature)],
            ObjectTrackSampleFps: 10,
            ObjectTrackMaxSide: 480,
            MaxObjectTracks: 32);
        ObjectTrackingResult hosted = await service.TrackAsync(
            link, scratch, probed.Width, probed.Height, probed.DurationSec, config, _ => Task.CompletedTask, CancellationToken.None);
        var identified = hosted.Tracks
            .Select((t, i) => t with { Id = $"r{i}", SourceIndex = 0 })
            .ToList();

        rpc["result"]!["regions"]!.ToJsonString()
            .Should().Be(JsonSerializer.SerializeToNode(identified, JsonSerializerOptions.Web)!.ToJsonString());
    }
}
