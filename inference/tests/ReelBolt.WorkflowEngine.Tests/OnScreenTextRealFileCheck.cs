using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReelBolt.Shared.Analysis;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class OnScreenTextRealFileFactAttribute : FactAttribute
{
    public OnScreenTextRealFileFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(OnScreenTextRealFileCheck.FileVariable))
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(OnScreenTextRealFileCheck.OutputVariable)))
            Skip = "Developer check: set the file and output folder variables to run the deterministic text pass on a real film.";
    }
}

public sealed class OnScreenTextRealFileCheck
{
    public const string FileVariable = "REELBOLT_TEXT_CHECK_FILE";
    public const string OutputVariable = "REELBOLT_TEXT_CHECK_OUT";

    [OnScreenTextRealFileFact]
    public async Task Segment_and_tile_a_real_film_without_calling_a_model()
    {
        string file = Environment.GetEnvironmentVariable(FileVariable)!;
        string output = Environment.GetEnvironmentVariable(OutputVariable)!;
        Directory.CreateDirectory(output);
        string scratch = Path.Combine(output, "scratch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        Stopwatch clock = Stopwatch.StartNew();
        MediaProbeResult source = await TextClips.ProbeAsync(file);
        OnScreenTextProducer producer = TextClips.Producer();
        OnScreenTextProducer.TextMeasure measure = await producer.MeasureAsync(file, source, scratch, CancellationToken.None);
        long segmentationMs = clock.ElapsedMilliseconds;

        var crops = measure.Segments.Take(OnScreenTextProducer.MaxSegmentsRead).Select(s => new TextCropSpec(s.Index, s.RepresentativeFrame, s.Box)).ToList();
        var sheets = OnScreenTextSheets.Plan(crops, source.Width, source.Height);
        foreach (TextSheet sheet in sheets)
        {
            byte[]? jpeg = await producer.RenderSheetAsync(file, scratch, sheet, measure.Fps, CancellationToken.None);
            Assert.NotNull(jpeg);
            await File.WriteAllBytesAsync(Path.Combine(output, $"sheet-{sheet.Index:00}.jpg"), jpeg!);
        }

        long totalMs = clock.ElapsedMilliseconds;
        var cells = sheets.SelectMany(s => s.Cells.Select(c => (Sheet: s.Index, Cell: c))).ToDictionary(x => x.Cell.SegmentIndex);
        var report = new
        {
            durationSec = source.DurationSec,
            fps = measure.Fps,
            sampleStepFrames = measure.Step,
            samples = measure.Samples,
            segmentCount = measure.Segments.Count,
            sheetCount = sheets.Count,
            segmentationMilliseconds = segmentationMs,
            segmentationAndSheetsMilliseconds = totalMs,
            segments = measure.Segments.Select(s => new
            {
                id = "x" + (s.Index + 1),
                startFrame = s.StartFrame,
                endFrame = s.EndFrame,
                precisionFrames = s.PrecisionFrames,
                box = s.Box,
                representativeFrame = s.RepresentativeFrame,
                sheet = cells.TryGetValue(s.Index, out var c) ? c.Sheet : (int?)null,
                cell = c.Cell?.Number
            })
        };
        await File.WriteAllTextAsync(Path.Combine(output, "segments.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Directory.Delete(scratch, recursive: true);
    }
}
