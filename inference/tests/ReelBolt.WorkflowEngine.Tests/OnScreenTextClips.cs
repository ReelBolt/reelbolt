using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class TextClipFactAttribute : FactAttribute
{
    public TextClipFactAttribute() => Skip = TextClipHost.Missing;
}

internal static class TextClipHost
{
    private static readonly Lazy<string?> MissingReason = new(Probe);

    internal static string? Missing => MissingReason.Value;

    internal const string Font = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";

    private static string? Probe()
    {
        if (FontHost.MissingFor([]) is { } missing)
            return missing;
        try
        {
            ProcessStartInfo info = new("ffmpeg") { RedirectStandardOutput = true };
            info.ArgumentList.Add("-hide_banner");
            info.ArgumentList.Add("-filters");
            using Process process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output.Contains("drawtext", StringComparison.Ordinal) ? null : "Requires an ffmpeg build with the drawtext filter.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "Requires an ffmpeg binary on PATH.";
        }
    }
}

internal sealed record TextOverlay(string Text, int From, int To, string X, string Y, int Size = 44);

internal static class TextClips
{
    public const string Moving = "color=c=black:size=320x180:rate=25,geq=r='128+100*sin(X/20+T*2)':g='128+100*sin(Y/15-T)':b='128+100*sin((X+Y)/25+T*3)',scale=1280:720,drawbox=x='mod(t*325,1200)':y=250:w=70:h=70:color=black:t=fill,drawbox=x='1100-mod(t*225,1000)':y=420:w=50:h=90:color=white:t=fill";
    public const string Noisy = Moving + ",noise=alls=20:allf=t:all_seed=3";
    public const string Flat = "color=c=0x404040:size=1280x720:rate=25";

    public static string Make(string directory, string name, string source, int frames, params TextOverlay[] overlays)
    {
        string path = Path.Combine(directory, name + ".mp4");
        string filter = overlays.Length == 0
            ? "null"
            : string.Join(',', overlays.Select(o =>
                $"drawtext=fontfile={TextClipHost.Font}:text='{o.Text}':fontsize={o.Size}:fontcolor=white:borderw=3:bordercolor=black:x={o.X}:y={o.Y}:enable='between(n,{o.From},{o.To})'"));
        ProcessStartInfo info = new("ffmpeg") { RedirectStandardError = true };
        foreach (string arg in new[]
        {
            "-y", "-loglevel", "error", "-f", "lavfi", "-i", source, "-vf", filter, "-frames:v", frames.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-c:v", "libx264", "-crf", "20", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-an", path
        })
            info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("ffmpeg failed: " + error);
        return path;
    }

    public static string NewScratch()
    {
        string directory = Path.Combine(Path.GetTempPath(), "text-pass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static OnScreenTextProducer Producer(ITextSheetReader? reader = null, ReelBolt.Shared.Inference.IInferenceProviderResolver? providers = null)
    {
        VideoEditingOptions options = new();
        return new OnScreenTextProducer(
            new FfmpegVideoToolRunner(options, NullLogger<FfmpegVideoToolRunner>.Instance),
            providers ?? new Moq.Mock<ReelBolt.Shared.Inference.IInferenceProviderResolver>().Object,
            reader ?? new FakeSheetReader(),
            options, NullLogger.Instance);
    }

    public static async Task<MediaProbeResult> ProbeAsync(string path)
    {
        VideoEditingOptions options = new();
        FfmpegVideoToolRunner runner = new(options, NullLogger<FfmpegVideoToolRunner>.Instance);
        return await new FfprobeMediaProbe(runner, options, NullLogger<FfprobeMediaProbe>.Instance).ProbeAsync(path, CancellationToken.None);
    }
}

internal sealed class FakeSheetReader(Func<int, string, string>? answer = null) : ITextSheetReader
{
    public List<(byte[] Jpeg, string Prompt)> Calls { get; } = [];

    public Task<string> ReadAsync(ReelBolt.Shared.Inference.ResolvedInferenceProvider provider, byte[] jpeg, string prompt, CancellationToken ct)
    {
        Calls.Add((jpeg, prompt));
        if (answer is null)
            throw new InvalidOperationException("No answer was scripted for this fake.");
        return Task.FromResult(answer(Calls.Count, prompt));
    }
}
