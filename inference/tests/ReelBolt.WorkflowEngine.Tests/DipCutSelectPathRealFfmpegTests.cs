#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A real VideoCompile run (real ffmpeg) of one source with two DipCut seams on the single-pass select path, with
/// xfade hidden from the filter probe so the planner demotes the seams to DipCut. Each dip darkens only its own window.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class DipCutSelectPathRealFfmpegTests
{
    private static readonly Guid ProjectId = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private const string SourceKey = "projects/p/userFiles/dip.mp4";
    private const double SeamOne = 2.0;
    private const double SeamTwo = 4.0;

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [FfmpegFact]
    public async Task Two_dips_on_the_select_path_darken_only_their_own_windows()
    {
        string root = NewRoot();
        try
        {
            string source = MakeSource(root);
            (string produced, List<IReadOnlyList<string>> commands, string edl) = await CompileAsync(root, source);

            string filterGraph = string.Join(' ', commands.SelectMany(c => c));
            filterGraph.Should().Contain("select=", "the single-pass select path carries the dips");
            filterGraph.Should().Contain("fade=t=out", "the planner demoted the seams to DipCut");

            List<double> seamCentres = System.Text.RegularExpressions.Regex.Matches(filterGraph, @"fade=t=in:st=([0-9.]+)")
                .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
            seamCentres.Should().HaveCount(2);

            double[] segmentLengths = JsonNode.Parse(edl)!["segments"]!.AsArray()
                .Select(n => n!["snappedEndSec"]!.GetValue<double>() - n["snappedStartSec"]!.GetValue<double>()).ToArray();
            double[] seamsFromSegments = [segmentLengths[0], segmentLengths[0] + segmentLengths[1]];
            for (int i = 0; i < 2; i++)
                seamCentres[i].Should().BeApproximately(seamsFromSegments[i], 1.0 / 30, $"dip {i} sits where the kept segments in the compile's own EDL meet");

            AssertDipsAreLocal(produced, seamCentres);
            double halfWindow = double.Parse(
                System.Text.RegularExpressions.Regex.Match(filterGraph, @"fade=t=in:st=[0-9.]+:d=([0-9.]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            AssertWindowEdgesAreSharp(produced, seamCentres[0], halfWindow);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [FfmpegFact]
    public void The_whole_program_fade_pair_blackens_the_film_and_fails_the_same_checks()
    {
        string root = NewRoot();
        try
        {
            string source = MakeSource(root);
            string old = Path.Combine(root, "old.mp4");
            Ff("-i", source, "-vf",
                "fade=t=out:st=1.7:d=0.3:color=black,fade=t=in:st=2:d=0.3:color=black,fade=t=out:st=3.7:d=0.3:color=black,fade=t=in:st=4:d=0.3:color=black",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "12", "-an", old);

            Action check = () => AssertDipsAreLocal(old, [SeamOne, SeamTwo]);

            check.Should().Throw<Exception>("the old chain keeps every frame outside the dip black");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void AssertDipsAreLocal(string produced, IReadOnlyList<double> seamCentres)
    {
        foreach (double t in new[] { 0.5, 3.0, 5.7 })
            Luma(produced, t).Should().BeGreaterThan(40, $"the frame at {t} s lies outside every dip");
        foreach (double t in seamCentres)
            Luma(produced, t).Should().BeLessThan(20, $"the frame at the seam centre {t} s is black");
    }

    private static void AssertWindowEdgesAreSharp(string produced, double seamCentre, double halfWindow)
    {
        const double frame = 1.0 / 30;
        int framesPerHalf = (int)Math.Round(halfWindow / frame);

        double before = Luma(produced, seamCentre - halfWindow - frame);
        double after = Luma(produced, seamCentre + halfWindow + frame);
        double[] darkening = Enumerable.Range(0, framesPerHalf + 1).Select(k => Luma(produced, seamCentre - halfWindow + k * frame)).ToArray();
        double[] brightening = Enumerable.Range(0, framesPerHalf + 1).Select(k => Luma(produced, seamCentre + k * frame)).ToArray();

        before.Should().BeGreaterThan(65, "the frame just before the window is untouched");
        after.Should().BeGreaterThan(65, "the frame just after the window is untouched");
        for (int k = 1; k < darkening.Length; k++)
            darkening[k].Should().BeLessThanOrEqualTo(darkening[k - 1] + 2, $"frame {k} of the fade-out is not brighter than the one before");
        for (int k = 1; k < brightening.Length; k++)
            brightening[k].Should().BeGreaterThanOrEqualTo(brightening[k - 1] - 2, $"frame {k} of the fade-in is not darker than the one before");
        darkening[0].Should().BeGreaterThan(60, "the fade-out starts from the full picture");
        brightening[^1].Should().BeGreaterThan(60, "the fade-in ends on the full picture");
    }

    private static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "dip-select-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private static string MakeSource(string root)
    {
        string source = Path.Combine(root, "red.mp4");
        Ff("-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=10", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "12", "-an", source);
        return source;
    }

    private static async Task<(string Path, List<IReadOnlyList<string>> Commands, string Edl)> CompileAsync(string root, string input)
    {
        VideoCompileStepExecutor.ResetXfadeAvailabilityCacheForTests();
        string analysisKey = "projects/p/agentFiles/video-analysis/e/dip-analysis.json";
        string work = Path.Combine(root, "run");
        Directory.CreateDirectory(work);
        var options = Options.Create(new VideoEditingOptions { ScratchPath = Path.Combine(work, "scratch"), MaxConcurrentJobs = 1, AnalyzeTimeoutSeconds = 120, CompileTimeoutSeconds = 300 });
        var real = new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance);
        var probe = new FfprobeMediaProbe(real, options, NullLogger<FfprobeMediaProbe>.Instance);
        List<VideoAnalysisShot> shots = Enumerable.Range(0, 5).Select(i => new VideoAnalysisShot($"s{i}", i * 2.0, (i + 1) * 2.0)).ToList();
        VideoAnalysisArtifact analysis = new(
            Version: 1, Media: new VideoAnalysisMedia(10.0, 30, 1, 320, 180),
            Shots: shots, SilenceSpans: [], Segments: [], Words: [], OfferedIds: shots.Select(s => s.Id).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false), Placements: null, OfferedPlacementIds: null);
        string? edlJson = null;
        var files = new Mock<IProjectFileWorkspace>();
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, destination, _) =>
            {
                if (key == analysisKey) File.WriteAllText(destination, JsonSerializer.Serialize(analysis, JsonOptions()));
                else File.Copy(input, destination, overwrite: true);
                return Task.CompletedTask;
            });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid pid, string path, string fileName, string _, CancellationToken _, string category) =>
            {
                if (fileName.EndsWith("-edl.json", StringComparison.Ordinal)) edlJson = File.ReadAllText(path);
                return "projects/" + pid + "/" + category + "/" + fileName;
            });
        var recorder = new VideoCompileRealFfmpegWorkspaceTests.RecordingRunner(new XfadeHidingRunner(real), Path.Combine(work, "preserved"));
        VideoCompileStepConfig config = new(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2), AnalysisStepOrder: 1)
        {
            RegisterProjectFile = false,
            LoudnessTarget = ProgramLoudness.Off,
            TransitionPolicy = VideoTransitionPolicy.Editor,
            DipCutMs = 600
        };
        string decision = JsonSerializer.Serialize(new
        {
            keep = new object[]
            {
                new { fromId = "s0", toId = "s0", reason = "a" },
                new { fromId = "s2", toId = "s2", reason = "b", transition = "DipToBlack" },
                new { fromId = "s4", toId = "s4", reason = "c", transition = "DipToBlack" }
            },
            editRationale = "dips",
            suggestedTitle = "T"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var analyzeStep = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), JsonOptions()) };
        var step = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, VideoCompileConfigJson = JsonSerializer.Serialize(config, JsonOptions()) };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyzeStep, step],
            AccumulatedOutput = decision,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(0, "Render", "{}", OutputStorageKey: SourceKey, ArtifactStorageKey: null),
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: analysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", decision, OutputStorageKey: null, ArtifactStorageKey: null)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        var executor = new VideoCompileStepExecutor(recorder, probe, files.Object, new Mock<IServiceScopeFactory>().Object, options, NullLogger<VideoCompileStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        VideoCompileStepExecutor.ResetXfadeAvailabilityCacheForTests();
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        JsonNode.Parse(result.Output).Should().NotBeNull();
        string produced = Path.Combine(work, "preserved", "edited.mp4");
        File.Exists(produced).Should().BeTrue();
        edlJson.Should().NotBeNull("the compile uploads its edit decision list");
        return (produced, recorder.Commands, edlJson!);
    }

    private sealed class XfadeHidingRunner(IVideoToolRunner inner) : IVideoToolRunner
    {
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, priority));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine, priority));

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => inner.RunFfprobeAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => inner.RunFfprobeAsync(args, timeout, ct, priority);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            workspace.RunFfmpegAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            workspace.RunFfmpegAsync(args, timeout, ct, onStdOutLine);

        private static async Task<VideoToolResult> Hide(IReadOnlyList<string> args, Task<VideoToolResult> run)
        {
            VideoToolResult result = await run;
            bool filterListing = args.Contains("-filters");
            return filterListing
                ? result with { StdOut = string.Join('\n', result.StdOut.Split('\n').Where(l => !l.Contains("xfade", StringComparison.Ordinal))) }
                : result;
        }
    }

    private static double Luma(string path, double atSec)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-ss", atSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", path, "-frames:v", "1", "-vf", "scale=1:1", "-pix_fmt", "gray", "-f", "rawvideo", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream buffer = new();
        p.StandardOutput.BaseStream.CopyTo(buffer);
        p.WaitForExit();
        buffer.Length.Should().Be(1, p.StandardError.ReadToEnd());
        return buffer.ToArray()[0];
    }

    private static void Ff(params string[] args)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, stderr);
    }
}
