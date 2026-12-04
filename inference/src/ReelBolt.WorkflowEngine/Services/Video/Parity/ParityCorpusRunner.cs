using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Text.Json;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>
/// Reads <c>&lt;run&gt;.compile.json</c> / <c>&lt;run&gt;.shadow.json</c> fact pairs from a directory and writes one
/// <c>&lt;run&gt;.parity.md</c> per pair. Offline: it measures nothing and starts no run.
/// </summary>
public static class ParityCorpusRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ParityReport> Run(string factsDir, string? outDir = null, ParityTolerances? tolerances = null)
    {
        var reports = new List<ParityReport>();
        foreach (var compilePath in Directory.EnumerateFiles(factsDir, "*.compile.json").OrderBy(p => p, StringComparer.Ordinal))
        {
            var runId = Path.GetFileName(compilePath)[..^".compile.json".Length];
            var shadowPath = Path.Combine(factsDir, runId + ".shadow.json");
            if (!File.Exists(shadowPath))
            {
                throw new FileNotFoundException($"run '{runId}' has compile facts but no shadow facts", shadowPath);
            }
            var compile = Read(compilePath);
            var shadow = Read(shadowPath);
            var report = Compare(runId, compile, shadow, tolerances, ReadExercised(Path.Combine(factsDir, runId + ".features.txt")));
            reports.Add(report);
            if (outDir is not null)
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, runId + ".parity.md"), ParityComparer.ToMarkdown(report));
            }
        }
        return reports;
    }

    /// <summary>
    /// Measures the compile output and the shadow render (two video files) with <see cref="ParityFactMeasurer"/>, compares
    /// them, and writes <c>&lt;runId&gt;.compile.json</c>, <c>&lt;runId&gt;.shadow.json</c> and <c>&lt;runId&gt;.parity.md</c> to <paramref name="outDir"/>.
    /// </summary>
    public static async Task<ParityReport> RunVideosAsync(
        string runId, string compileVideo, string shadowVideo, string outDir,
        ParityFactMeasurer? measurer = null, ParityTolerances? tolerances = null, IReadOnlyList<string>? exercisedFeatures = null,
        CancellationToken ct = default)
    {
        ValidateRunId(runId);
        measurer ??= ParityFactMeasurer.CreateDefault();
        ParityFacts compile = await measurer.MeasureAsync(compileVideo, ct).ConfigureAwait(false);
        ParityFacts shadow = await measurer.MeasureAsync(shadowVideo, ct).ConfigureAwait(false);
        ParityReport report = Compare(runId, compile, shadow, tolerances, exercisedFeatures);
        Directory.CreateDirectory(outDir);
        File.WriteAllText(Path.Combine(outDir, runId + ".compile.json"), JsonSerializer.Serialize(compile, Json));
        File.WriteAllText(Path.Combine(outDir, runId + ".shadow.json"), JsonSerializer.Serialize(shadow, Json));
        File.WriteAllText(Path.Combine(outDir, runId + ".parity.md"), ParityComparer.ToMarkdown(report));
        return report;
    }

    /// <summary>
    /// The report entry: for each <c>&lt;edition&gt;.compile.mp4</c> with an <c>&lt;edition&gt;.render.mp4</c>, measures both films
    /// (<see cref="ParityCheckMeasurer"/>), reads the run's own outputs (<c>.plan.json</c> = <see cref="CheckRunPlan"/>, <c>.config.json</c> = the
    /// VideoCompileStepConfig, <c>.drops.json</c> = <see cref="ParityDrop"/> list, <c>.render.quality.json</c> = <see cref="ParityQualityReport"/>),
    /// and writes <c>&lt;edition&gt;.report.json</c> and <c>&lt;edition&gt;.report.md</c>. A file that is absent or unreadable leaves that input null, which
    /// fails its check as "not measured". Nothing here decides anything; the report is the output.
    /// </summary>
    public static async Task<IReadOnlyList<(ParityCheckInput Input, EditionReport Report)>> MeasureAndReportAsync(
        string factsDir, ParityCheckMeasurer measurer, CancellationToken ct = default)
    {
        var results = new List<(ParityCheckInput, EditionReport)>();
        foreach (var compilePath in Directory.EnumerateFiles(factsDir, "*.compile.mp4").OrderBy(p => p, StringComparer.Ordinal))
        {
            var edition = Path.GetFileName(compilePath)[..^".compile.mp4".Length];
            ValidateRunId(edition);
            var renderPath = Path.Combine(factsDir, edition + ".render.mp4");
            if (!File.Exists(renderPath))
            {
                throw new FileNotFoundException($"edition '{edition}' has a compile film but no render film", renderPath);
            }
            var plan = ReadOrNull<CheckRunPlan>(Path.Combine(factsDir, edition + ".plan.json")) ?? new CheckRunPlan(null);
            var drops = ReadOrNull<List<ParityDrop>>(Path.Combine(factsDir, edition + ".drops.json"));
            var quality = ReadOrNull<ParityQualityReport>(Path.Combine(factsDir, edition + ".render.quality.json"));
            var config = ReadOrNull<ReelBolt.Shared.Workflows.VideoCompileStepConfig>(Path.Combine(factsDir, edition + ".config.json"));
            var sources = new CheckRunSources(
                drops?.Where(d => d.Reason == ReelBolt.Shared.Workflows.RunTimeline.TimelineDropReason.NoParity).Select(d => $"{d.Family ?? "unknown"}:{d.Id}").ToList(),
                quality?.Count(ParityProducers.CutInsideSentence),
                quality?.Count(ParityProducers.CutMidWord),
                config is null ? null : ReelBolt.Shared.Editing.VideoCompileParityInventory.MembersSet(config));
            var input = await measurer.MeasureAsync(edition, compilePath, renderPath, plan, sources, ct: ct).ConfigureAwait(false);
            var report = ParityCheck.Evaluate(input);
            File.WriteAllText(Path.Combine(factsDir, edition + ".report.json"), ParityCheck.ToJson(report));
            File.WriteAllText(Path.Combine(factsDir, edition + ".report.md"), ParityCheck.ToMarkdown(report));
            results.Add((input, report));
        }
        return results;
    }

    private static T? ReadOrNull<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The report for one run. Features the run exercised (a <c>&lt;run&gt;.features.txt</c> list, one coverage name per
    /// line) get evidence from the film-wide facts, capped at Approximate; every other feature has no evidence and is Missing.
    /// </summary>
    private static ParityReport Compare(string runId, ParityFacts compile, ParityFacts shadow, ParityTolerances? tolerances, IReadOnlyList<string>? exercised)
    {
        var first = ParityComparer.Compare(runId, compile, shadow, tolerances);
        if (exercised is null || exercised.Count == 0)
        {
            return first;
        }
        return ParityComparer.Compare(runId, compile, shadow, tolerances, ParityComparer.EvidenceFromFacts(exercised, first.Facts));
    }

    private static IReadOnlyList<string>? ReadExercised(string path) =>
        File.Exists(path)
            ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList()
            : null;

    private static void ValidateRunId(string runId)
    {
        if (string.IsNullOrEmpty(runId) || runId.Length > 80 || !runId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-') || runId.StartsWith('.'))
        {
            throw new ArgumentException("run id must be 1-80 letters, digits, '.', '_' or '-' and not start with '.'", nameof(runId));
        }
    }

    private static ParityFacts Read(string path)
    {
        var facts = JsonSerializer.Deserialize<ParityFacts>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException($"{path} is empty");
        // A missing durationSec or frameRate deserializes to 0; a film that cannot be timed is not a measured film.
        if (facts.DurationSec <= 0 || facts.FrameRate <= 0)
        {
            throw new InvalidDataException($"{path} has no durationSec or frameRate");
        }
        return facts;
    }
}
