using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Metering;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The <c>cutpoints</c> screening kind: where a cut is clean and where it breaks. It reads the media's already stored kinds for the
/// same digest and the same organization (read-only, through the engine's mapping of <c>media_analysis_results</c>), measures a 10 ms
/// energy envelope from one 16 kHz mono decode, and hands both to <see cref="CutPointScorer"/>. Inputs that are not stored are named
/// not measured in the result and lower what it claims; none is ever run or billed here.
/// </summary>
public sealed class CutpointsScreeningProducer(
    IVideoToolRunner runner,
    IOptions<VideoEditingOptions> options,
    IDbContextFactory<WorkflowEngineDbContext>? dbFactory = null) : IScreeningProducer
{
    public const int ReadChunkBytes = 1 << 20;

    private static readonly string[] StoredKinds =
    [
        MediaAnalysisKinds.Transcript,
        MediaAnalysisKinds.Silence,
        MediaAnalysisKinds.Shots,
        MediaAnalysisKinds.Motion,
        MediaAnalysisKinds.Events,
        MediaAnalysisKinds.Beats,
        MediaAnalysisKinds.Transitions,
        MediaAnalysisKinds.Audio,
        "text",
    ];

    public string Kind => MediaAnalysisKinds.Cutpoints;

    public async Task<MediaAnalysisKindOutcome> RunAsync(ScreeningRun run, CancellationToken ct)
    {
        Stopwatch clock = Stopwatch.StartNew();
        MediaProbeResult source = run.Source;
        bool hasAudio = !string.IsNullOrWhiteSpace(source.AudioCodec);
        bool hasPicture = source.Width > 0 && source.Height > 0;
        if (!hasAudio && !hasPicture)
        {
            return new MediaAnalysisKindOutcome(Kind, false, null, null, CutPointFormat.NothingToMeasure, null, false, NotApplicable: true);
        }

        if (source.DurationSec > CutPointFormat.MaxDurationSec)
        {
            return Fail(CutPointFormat.SourceTooLong);
        }

        string digest = await HashAsync(run.LocalPath, ct).ConfigureAwait(false);
        string mediaKey = digest[..16];
        (IReadOnlyDictionary<string, string> stored, string? storedNote) = await LoadStoredAsync(digest, ct).ConfigureAwait(false);

        HashSet<string> failed = [];
        CutPointEnvelope? envelope = null;
        if (hasAudio)
        {
            envelope = await DecodeEnvelopeAsync(run.LocalPath, ct).ConfigureAwait(false);
            if (envelope is null)
            {
                failed.Add(CutPointInputNames.Acoustics);
            }
        }

        double? fps = source.FpsNum > 0 && source.FpsDen > 0 ? source.FpsNum / (double)source.FpsDen : null;
        CutPointInputs inputs = CutPointStoredInputs.Assemble(mediaKey, source.DurationSec, fps, envelope, stored, failed);
        CutPointResult result = CutPointScorer.Score(inputs);
        if (result.Inputs.All(i => i.State != CutPointFormat.Ready))
        {
            return Fail(CutPointFormat.NothingToMeasure);
        }

        if (storedNote is not null)
        {
            result = result with { Notes = [.. result.Notes, storedNote] };
        }

        return new MediaAnalysisKindOutcome(
            Kind,
            true,
            System.Text.Json.JsonSerializer.Serialize(result, CutPointFormat.Json),
            System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    candidateCount = result.Candidates.Count,
                    clean = result.Counts.Clean,
                    usable = result.Counts.Usable,
                    risky = result.Counts.Risky,
                    noCutShare = result.Counts.NoCutShare,
                    inputsReady = result.Inputs.Count(i => i.State == CutPointFormat.Ready),
                },
                CutPointFormat.Json),
            null,
            clock.Elapsed.TotalSeconds,
            false);
    }

    private async Task<(IReadOnlyDictionary<string, string> Stored, string? Note)> LoadStoredAsync(string digest, CancellationToken ct)
    {
        Guid? organizationId = UsageScope.Current?.OrganizationId;
        if (dbFactory is null || organizationId is null)
        {
            return (new Dictionary<string, string>(), "stored kinds were not read: the organization of this run is unknown, so no other kind's result was used");
        }

        await using WorkflowEngineDbContext db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        List<MediaAnalysisResult> rows = await db.MediaAnalysisResults.AsNoTracking()
            .Where(r => r.OrganizationId == organizationId && r.Digest == digest && StoredKinds.Contains(r.Kind))
            .ToListAsync(ct).ConfigureAwait(false);
        Dictionary<string, string> stored = rows
            .GroupBy(r => r.Kind)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).First().ResultJson);
        return (stored, null);
    }

    private async Task<CutPointEnvelope?> DecodeEnvelopeAsync(string path, CancellationToken ct)
    {
        VideoEditingOptions o = options.Value;
        string scratch = Path.Combine(string.IsNullOrWhiteSpace(o.ScratchPath) ? Path.GetTempPath() : o.ScratchPath, $"cutpoints-{Guid.NewGuid():N}.pcm");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
            VideoToolResult decoded = await runner.RunFfmpegAsync(BuildArgs(path, o.FfmpegThreads, scratch), SourceTimeoutPolicy.Analyze(o), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!decoded.Succeeded || !File.Exists(scratch))
            {
                return null;
            }

            CutPointEnvelopeBuilder builder = new();
            await using FileStream stream = new(scratch, FileMode.Open, FileAccess.Read, FileShare.Read, ReadChunkBytes, useAsync: true);
            byte[] buffer = new byte[ReadChunkBytes];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                builder.Append(buffer.AsSpan(0, read));
            }

            return builder.Hops == 0 ? null : builder.Complete();
        }
        finally
        {
            TryDelete(scratch);
        }
    }

    public static string[] BuildArgs(string inputPath, int threads, string outputPath) =>
    [
        "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
        .. UserMediaInputFormats.InputOptions(),
        "-threads", threads.ToString(CultureInfo.InvariantCulture),
        "-i", inputPath,
        "-vn", "-sn",
        "-t", (CutPointFormat.MaxDurationSec + 1).ToString(CultureInfo.InvariantCulture),
        "-ac", "1",
        "-ar", CutPointEnvelopeBuilder.SampleRate.ToString(CultureInfo.InvariantCulture),
        "-c:a", "pcm_s16le",
        "-f", "s16le",
        outputPath,
    ];

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private MediaAnalysisKindOutcome Fail(string code) => new(Kind, false, null, null, code, null, false);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
