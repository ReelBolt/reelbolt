using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Tests;

internal sealed class TransitionsClipHarness : IDisposable
{
    public const int Width = 320;
    public const int Height = 180;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "transitions-clips", Guid.NewGuid().ToString("N"));
    private readonly VideoEditingOptions _options;
    private readonly IVideoToolRunner _runner;

    public TransitionsClipHarness()
    {
        Directory.CreateDirectory(_root);
        _options = new VideoEditingOptions { ScratchPath = Path.Combine(_root, "scratch"), MaxConcurrentJobs = 1, AnalyzeTimeoutSeconds = 120 };
        _runner = new FfmpegVideoToolRunner(_options, NullLogger<FfmpegVideoToolRunner>.Instance);
    }

    public static string Rate(int num, int den) => den == 1 ? num.ToString(CultureInfo.InvariantCulture) : $"{num}/{den}";

    public static string Scene(string source, int num, int den) => $"{source}=s={Width}x{Height}:r={Rate(num, den)}";

    public async Task<TransitionsResult> DetectAsync(IReadOnlyList<string> sources, string graph, int num, int den, string extension = "mp4", params string[] outputArgs)
    {
        string clip = Path.Combine(_root, $"{Guid.NewGuid():N}.{extension}");
        List<string> args = ["-nostdin", "-hide_banner", "-y", "-loglevel", "error"];
        foreach (string source in sources)
        {
            args.AddRange(["-f", "lavfi", "-i", source]);
        }

        args.AddRange(["-filter_complex", graph, "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "14", "-pix_fmt", "yuv420p", "-g", "50"]);
        args.AddRange(outputArgs);
        args.Add(clip);
        VideoToolResult made = await _runner.RunFfmpegAsync(args, TimeSpan.FromMinutes(2), CancellationToken.None);
        made.Succeeded.Should().BeTrue(made.StdErr);

        TransitionsScreeningProducer producer = new(_runner, Options.Create(_options));
        MediaProbeResult probe = new(10, num, den, Width, Height, "h264", null, null);
        MediaAnalysisKindOutcome outcome = await producer.RunAsync(new ScreeningRun(clip, probe), CancellationToken.None);
        outcome.Ok.Should().BeTrue(outcome.Reason);
        return System.Text.Json.JsonSerializer.Deserialize<TransitionsResult>(outcome.ResultJson!, TransitionsFormat.Json)!;
    }

    public static string Trim(int index, int frames, string tail = "") =>
        $"[{index}:v]trim=end_frame={frames},setpts=PTS-STARTPTS{tail}[s{index}]";

    public static string Concat(int count) =>
        string.Concat(Enumerable.Range(0, count).Select(i => $"[s{i}]")) + $"concat=n={count}:v=1:a=0[v]";

    public static void Check(TransitionBoundaryItem boundary, int num, int den, double start)
    {
        boundary.StartSec.Should().BeApproximately(start + boundary.FirstFrame * den / (double)num, 0.0000011);
        boundary.EndSec.Should().BeApproximately(start + boundary.LastFrame * den / (double)num, 0.0000011);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }
}
