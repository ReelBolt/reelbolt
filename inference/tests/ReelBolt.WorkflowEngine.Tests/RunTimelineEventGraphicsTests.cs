#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Graphics on an event: an overlay naming an e{n} id starts on that moment; the p{n} path is unchanged.</summary>
public class RunTimelineEventGraphicsTests
{
    private const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    private const string SourceVideoKey = "projects/p/outputFiles/e/render.mp4";

    private static JsonSerializerOptions Json() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static VideoAnalysisArtifact Artifact(double seconds, int width, int height, params (string Id, double Sec, VideoEventRegion? Region)[] events) => new VideoAnalysisArtifact(
        Version: 1,
        Media: new VideoAnalysisMedia(seconds, 30, 1, width, height),
        Shots: [new VideoAnalysisShot("s0", 0.0, seconds)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Placements: [new VideoAnalysisPlacement("p0", "s0", "CenterBand", new VideoAnalysisRect(0.0, 1.0 / 3, 1.0, 1.0 / 3), "Event", 1.5, seconds, 1.0, "Light", 0)],
        OfferedPlacementIds: ["p0"]) with
    {
        Events = events.Select(e => new VideoAnalysisRenderEvent(e.Id, "event", "event", (int)Math.Round(e.Sec * 30), e.Sec, 0, null, "Flash", "Pixels", 0.9, e.Region)).ToList(),
        OfferedEventIds = events.Select(e => e.Id).ToList()
    };

    private static string Plan(params object[] overlays) =>
        JsonSerializer.Serialize(new { overlays, planRationale = "test" }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static object Overlay(string placementId, string eventId, string kind, string text = "Hello") =>
        new { placementId, eventId, kind, text, subtext = "", duration = "Medium", emphasis = "Normal", reason = "test" };

    private sealed record Run(StepExecutionResult Result, JsonElement Edl, string? Graph, string? OutputCopy);


    // ---- layout words ----

    [Theory]
    [InlineData("LowerThird", 0.5, 0.1, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Title", 0.5, 0.1, "CenterBand", 0.0, 1.0 / 3, 1.0)]
    [InlineData("Callout", 0.5, 0.1, "UpperThird", 0.0, 0.0, 1.0)]
    [InlineData("Callout", 0.1, 0.9, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Tag", 0.8, 0.2, "UpperThird", 2.0 / 3, 0.0, 1.0 / 3)]
    [InlineData("Tag", 0.2, 0.5, "CenterBand", 0.0, 1.0 / 3, 1.0 / 3)]
    [InlineData("", 0.5, 0.9, "LowerThird", 0.0, 2.0 / 3, 1.0)]
    [InlineData("Banner", 0.5, 0.5, "CenterBand", 0.0, 1.0 / 3, 1.0)]
    public void Each_kind_word_has_its_own_layout(string kind, double cx, double cy, string band, double x, double y, double w)
    {
        (string region, VideoAnalysisRect rect) = EventOverlayLayout.For(kind, new VideoEventRegion(cx - 0.05, cy - 0.05, 0.1, 0.1));

        region.Should().Be(band);
        rect.X.Should().BeApproximately(x, 1e-9);
        rect.Y.Should().BeApproximately(y, 1e-9);
        rect.W.Should().BeApproximately(w, 1e-9);
        rect.H.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Fact]
    public void An_event_without_a_region_lays_a_callout_out_in_the_centre_band()
    {
        EventOverlayLayout.For("Callout", null).Region.Should().Be("CenterBand");
    }

    [Fact]
    public void The_event_id_round_trips_and_defaults_to_empty()
    {
        new MotionGraphicsOverlay().EventId.Should().BeEmpty();
        MotionGraphicsOverlay back = JsonSerializer.Deserialize<MotionGraphicsOverlay>("{\"eventId\":\"e3\",\"kind\":\"Tag\"}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        back.EventId.Should().Be("e3");
        back.PlacementId.Should().BeEmpty();
    }

    // ---- compile: golden on / identity off ----






    // ---- real ffmpeg end to end ----


    private static void Ffmpeg(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
    }
}
