using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>Real-ffmpeg fixtures for the parity report tests: a cue sound, and films whose audio is a base track plus the cue mixed in at given times.</summary>
internal static class ParityTestMedia
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    internal static string Ffmpeg(string args)
    {
        var psi = new ProcessStartInfo("ffmpeg", "-hide_banner -nostdin -loglevel info " + args) { RedirectStandardError = true, RedirectStandardOutput = true };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
        return err;
    }

    /// <summary>The cue's own sound: 0.4 s of a 1500 Hz tone with a 20 ms fade in and a 50 ms fade out.</summary>
    internal static string CueWav(string path)
    {
        Ffmpeg($"-f lavfi -i sine=frequency=1500:sample_rate=48000:duration=0.4 -af \"afade=t=in:d=0.02,afade=t=out:st=0.35:d=0.05,volume=3\" -y \"{path}\"");
        return path;
    }

    /// <summary>
    /// A film: <paramref name="videoIn"/> is the ffmpeg input of the picture (a lavfi source or a real clip excerpt). The base audio is the
    /// input's own audio (<paramref name="baseLavfi"/> null) or a lavfi source (a stand-in for speech). Each cue wav is mixed in at its time.
    /// </summary>
    internal static string Film(string path, string videoIn, string cueWav, IReadOnlyList<double> cueAtSec, double durSec, string? baseLavfi = null,
        double gainDb = 0, string vf = "null", string x264 = "-preset medium -crf 23")
    {
        string baseIn = baseLavfi is null ? "" : $"-f lavfi -i \"{baseLavfi}\"";
        string baseLabel = baseLavfi is null ? "[0:a]" : "[2:a]";
        var parts = new List<string>();
        var labels = new List<string> { "[base]" };
        parts.Add($"{baseLabel}anull[base]");
        if (cueAtSec.Count > 0)
        {
            parts.Add($"[1:a]asplit={cueAtSec.Count}{string.Concat(Enumerable.Range(0, cueAtSec.Count).Select(i => $"[s{i}]"))}");
        }
        for (int i = 0; i < cueAtSec.Count; i++)
        {
            int ms = (int)Math.Round(cueAtSec[i] * 1000);
            parts.Add($"[s{i}]adelay={ms}|{ms}[c{i}]");
            labels.Add($"[c{i}]");
        }
        string mix = labels.Count == 1
            ? $"{labels[0]}volume={gainDb.ToString(Inv)}dB[a]"
            : $"{string.Concat(labels)}amix=inputs={labels.Count}:normalize=0:duration=first,volume={gainDb.ToString(Inv)}dB[a]";
        parts.Add($"[0:v]{vf}[v]");
        parts.Add(mix);
        string graph = string.Join(";", parts);
        Ffmpeg($"{videoIn} -i \"{cueWav}\" {baseIn} -filter_complex \"{graph}\" -map \"[v]\" -map \"[a]\" -t {durSec.ToString(Inv)} -c:v libx264 {x264} -pix_fmt yuv420p -c:a aac -ar 48000 -y \"{path}\"");
        return path;
    }

    internal const string Testsrc3s = "-f lavfi -i testsrc2=s=160x90:r=25:d=3";

    /// <summary>A loud 300 Hz tone for the whole film, the stand-in for speech that covers the cue.</summary>
    internal const string SpeechTone = "sine=frequency=300:sample_rate=48000:duration=3,volume=3";

    /// <summary>Speech runs of a clip's audio: the stretches between silences (ffmpeg silencedetect), in seconds from the start of the excerpt.</summary>
    internal static List<(double Start, double End)> SpeechRuns(string film, double durSec)
    {
        string err = Ffmpeg($"-i \"{film}\" -map 0:a:0 -af silencedetect=noise=-35dB:d=0.4 -f null -");
        var starts = Regex.Matches(err, @"silence_start: (?<v>[0-9.]+)").Select(m => double.Parse(m.Groups["v"].Value, Inv)).ToList();
        var ends = Regex.Matches(err, @"silence_end: (?<v>[0-9.]+)").Select(m => double.Parse(m.Groups["v"].Value, Inv)).ToList();
        var runs = new List<(double, double)>();
        double cursor = 0;
        for (int i = 0; i < starts.Count; i++)
        {
            if (starts[i] - cursor > 0.15)
            {
                runs.Add((cursor, starts[i]));
            }
            cursor = i < ends.Count ? ends[i] : durSec;
        }
        if (durSec - cursor > 0.15)
        {
            runs.Add((cursor, durSec));
        }
        return runs;
    }

    internal static string? CorpusClip()
    {
        // The Wikimedia clips are not in the repository: PARITY_CORPUS_MEDIA names the directory that holds the c04 file.
        string? dir = Environment.GetEnvironmentVariable("PARITY_CORPUS_MEDIA");
        return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? Directory.GetFiles(dir, "c04-*.webm").FirstOrDefault() : null;
    }
}

/// <summary>A test that needs ffmpeg and the real Wikimedia c04 clip: shown as skipped, with the reason, where either is missing.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ParityRealClipFactAttribute : ParityFfmpegFactAttribute
{
    public ParityRealClipFactAttribute()
    {
        Skip ??= X264Host.Missing;
        if (Skip is null && ParityTestMedia.CorpusClip() is null)
        {
            Skip = "the corpus clip c04 is not on this machine (set PARITY_CORPUS_MEDIA to the directory that holds it)";
        }
    }
}
