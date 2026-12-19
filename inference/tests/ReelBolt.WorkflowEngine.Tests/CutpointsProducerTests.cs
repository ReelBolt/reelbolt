using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Metering;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CutpointsProducerTests
{
    private static FfmpegVideoToolRunner Runner(VideoEditingOptions options) => new(options, NullLogger<FfmpegVideoToolRunner>.Instance);

    private static CutpointsScreeningProducer Producer(VideoEditingOptions? options = null, IDbContextFactory<WorkflowEngineDbContext>? db = null)
    {
        VideoEditingOptions o = options ?? new VideoEditingOptions();
        return new CutpointsScreeningProducer(Runner(o), Options.Create(o), db);
    }

    private static byte[] Pcm(params (double Seconds, double Amplitude)[] parts)
    {
        List<byte> bytes = [];
        double phase = 0;
        foreach ((double seconds, double amplitude) in parts)
        {
            int n = (int)(seconds * 16000);
            for (int i = 0; i < n; i++)
            {
                phase += 2 * Math.PI * 440 / 16000;
                short v = (short)(amplitude * 32767 * Math.Sin(phase));
                bytes.Add((byte)(v & 0xff));
                bytes.Add((byte)((v >> 8) & 0xff));
            }
        }

        return bytes.ToArray();
    }

    private static string Wav(string path, byte[] pcm)
    {
        using FileStream f = File.Create(path);
        using BinaryWriter w = new(f);
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + pcm.Length);
        w.Write("WAVEfmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(16000);
        w.Write(32000);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8.ToArray());
        w.Write(pcm.Length);
        w.Write(pcm);
        return path;
    }

    [Fact]
    public void The_decode_carries_the_input_restrictions_the_other_samplers_carry()
    {
        string[] args = CutpointsScreeningProducer.BuildArgs("/in.mp4", 2, "/out.pcm");

        args.Should().ContainInConsecutiveOrder("-protocol_whitelist", "file");
        args.Should().ContainInConsecutiveOrder("-format_whitelist", UserMediaInputFormats.Whitelist);
    }

    [Fact]
    public void The_producer_serves_the_cutpoints_kind()
    {
        Producer().Kind.Should().Be(MediaAnalysisKinds.Cutpoints);
    }

    [Fact]
    public async Task A_file_with_neither_sound_nor_picture_is_not_applicable_by_name()
    {
        MediaAnalysisKindOutcome outcome = await Producer().RunAsync(
            new ScreeningRun("/none.bin", new MediaProbeResult(10, 0, 1, 0, 0, null, null, null)), CancellationToken.None);

        outcome.Should().Match<MediaAnalysisKindOutcome>(o => !o.Ok && o.NotApplicable && o.Reason == CutPointFormat.NothingToMeasure);
    }

    [Fact]
    public async Task A_source_longer_than_the_bound_is_refused_by_name_before_any_read()
    {
        MediaProbeResult tooLong = new(3 * 3600, 30, 1, 1920, 1080, "h264", "aac", 48000);

        MediaAnalysisKindOutcome outcome = await Producer().RunAsync(new ScreeningRun("/none.mp4", tooLong), CancellationToken.None);

        outcome.Should().Match<MediaAnalysisKindOutcome>(o => !o.Ok && !o.NotApplicable && o.Reason == CutPointFormat.SourceTooLong);
    }

    [Fact]
    public void The_envelope_follows_the_level_of_synthetic_pcm_whatever_the_chunking()
    {
        byte[] pcm = Pcm((1.0, 0.5), (1.0, 0.05), (1.0, 0));
        CutPointEnvelopeBuilder whole = new();
        whole.Append(pcm);
        CutPointEnvelopeBuilder odd = new();
        for (int i = 0; i < pcm.Length; i += 777)
        {
            odd.Append(pcm.AsSpan(i, Math.Min(777, pcm.Length - i)));
        }

        CutPointEnvelope a = whole.Complete();
        CutPointEnvelope b = odd.Complete();

        a.Db.Count.Should().Be(300);
        a.Db.Should().Equal(b.Db);
        a.Db[50].Should().BeApproximately(-9.0f, 0.5f);
        a.Db[150].Should().BeApproximately(-29.0f, 0.5f);
        a.Db[250].Should().Be(CutPointEnvelopeBuilder.FloorDb);
    }

    [FfmpegToolsFact]
    public async Task A_decoded_file_gives_candidates_from_acoustics_alone_and_leaves_no_scratch()
    {
        string root = Path.Combine(Path.GetTempPath(), "cutpoints-wav", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string wav = Wav(Path.Combine(root, "talk.wav"), Pcm((2.0, 0.3), (0.6, 0.0), (2.0, 0.3)));
        VideoEditingOptions options = new() { ScratchPath = Path.Combine(root, "scratch") };

        MediaAnalysisKindOutcome outcome = await Producer(options).RunAsync(
            new ScreeningRun(wav, new MediaProbeResult(4.6, 0, 1, 0, 0, null, "pcm_s16le", 16000)), CancellationToken.None);

        outcome.Ok.Should().BeTrue();
        CutPointResult result = JsonSerializer.Deserialize<CutPointResult>(outcome.ResultJson!, CutPointFormat.Json)!;
        result.Inputs.Single(i => i.Name == CutPointInputNames.Acoustics).State.Should().Be(CutPointFormat.Ready);
        result.Inputs.Single(i => i.Name == CutPointInputNames.Transcript).State.Should().Be(CutPointFormat.NotMeasured);
        result.Notes.Should().Contain(n => n.Contains("organization"));
        CutPointCandidate c = result.Candidates.Single();
        c.TimeSec.Should().BeApproximately(2.3, 0.08);
        c.Grade.Should().Be(CutPointFormat.Usable);
        Directory.GetFiles(Path.Combine(root, "scratch")).Should().BeEmpty();
        Directory.Delete(root, true);
    }

    [FfmpegToolsFact]
    public async Task A_file_ffmpeg_cannot_decode_is_a_failed_input_and_with_nothing_else_stored_a_named_failure()
    {
        string root = Path.Combine(Path.GetTempPath(), "cutpoints-bad", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string bad = Path.Combine(root, "bad.mp4");
        await File.WriteAllTextAsync(bad, "not a video");
        VideoEditingOptions options = new() { ScratchPath = Path.Combine(root, "scratch") };

        MediaAnalysisKindOutcome outcome = await Producer(options).RunAsync(
            new ScreeningRun(bad, new MediaProbeResult(10, 0, 1, 0, 0, null, "aac", 48000)), CancellationToken.None);

        outcome.Should().Match<MediaAnalysisKindOutcome>(o => !o.Ok && o.Reason == CutPointFormat.NothingToMeasure);
        Directory.GetFiles(Path.Combine(root, "scratch")).Should().BeEmpty();
        Directory.Delete(root, true);
    }

    [FfmpegToolsFact]
    public async Task Stored_kinds_of_the_same_digest_and_organization_are_read_and_another_organizations_are_not()
    {
        string root = Path.Combine(Path.GetTempPath(), "cutpoints-db", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string wav = Wav(Path.Combine(root, "talk.wav"), Pcm((2.0, 0.3), (0.6, 0.0), (2.0, 0.3)));
        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(wav)));
        Guid org = Guid.NewGuid();
        string dbName = "cutpoints-" + Guid.NewGuid().ToString("N");
        DbContextOptions<WorkflowEngineDbContext> dbOptions = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(dbName).Options;
        await using (WorkflowEngineDbContext seed = new(dbOptions))
        {
            seed.MediaAnalysisResults.Add(Row(org, digest, "transcript", "{\"words\":[{\"text\":\"hello.\",\"startSec\":0.2,\"endSec\":2.1,\"estimated\":false},{\"text\":\"again\",\"startSec\":2.5,\"endSec\":4.4,\"estimated\":false}],\"truncated\":false}"));
            seed.MediaAnalysisResults.Add(Row(Guid.NewGuid(), digest, "shots", "{\"shots\":[{\"startSec\":0,\"endSec\":2.3},{\"startSec\":2.3,\"endSec\":4.6}],\"truncated\":false}"));
            await seed.SaveChangesAsync();
        }

        VideoEditingOptions options = new() { ScratchPath = Path.Combine(root, "scratch") };
        MediaProbeResult probe = new(4.6, 25, 1, 640, 360, "h264", "pcm_s16le", 16000);
        using IDisposable scope = UsageScope.Begin(org, null, null, null, null, UsageSource.Editor);

        MediaAnalysisKindOutcome outcome = await Producer(options, new Factory(dbOptions)).RunAsync(new ScreeningRun(wav, probe), CancellationToken.None);

        CutPointResult result = JsonSerializer.Deserialize<CutPointResult>(outcome.ResultJson!, CutPointFormat.Json)!;
        result.Inputs.Single(i => i.Name == CutPointInputNames.Transcript).State.Should().Be(CutPointFormat.Ready);
        result.Inputs.Single(i => i.Name == CutPointInputNames.Shots).State.Should().Be(CutPointFormat.NotMeasured);
        result.Candidates.Should().Contain(c => c.Reasons.SentenceEnd == true && c.Reasons.Agreement == CutPointFormat.Agree);
        result.Notes.Should().NotContain(n => n.Contains("organization"));
        Directory.Delete(root, true);
    }

    [Fact]
    public void A_stored_result_that_cannot_be_read_is_named_failed_and_never_an_empty_claim()
    {
        HashSet<string> failed = [];
        Dictionary<string, string> stored = new() { ["transcript"] = "{not json", ["shots"] = "{\"nothing\":1}" };

        CutPointInputs inputs = CutPointStoredInputs.Assemble("0123456789abcdef", 10, 25, null, stored, failed);
        CutPointResult result = CutPointScorer.Score(inputs);

        failed.Should().BeEquivalentTo([CutPointInputNames.Transcript, CutPointInputNames.Shots]);
        result.Inputs.Single(i => i.Name == CutPointInputNames.Transcript).State.Should().Be(CutPointFormat.Failed);
        inputs.Words.Should().BeNull();
        inputs.Shots.Should().BeNull();
    }

    private static MediaAnalysisResult Row(Guid org, string digest, string kind, string json) => new()
    {
        Id = Guid.NewGuid(),
        OrganizationId = org,
        Digest = digest,
        Kind = kind,
        ResultJson = json,
        SummaryJson = "{}",
        CreatedAt = DateTime.UtcNow,
    };

    private sealed class Factory(DbContextOptions<WorkflowEngineDbContext> options) : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() => new(options);
    }
}
