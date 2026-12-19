using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Events;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class AudioTimelineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reelbolt-audio-timeline-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private AudioScreeningProducer Producer(byte[] wav)
    {
        var audio = new Mock<IAudioExtractor>();
        audio
            .Setup(a => a.ExtractWavRangeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, double, double, CancellationToken>((input, output, _, _, _) =>
            {
                File.WriteAllBytes(output, wav);
            })
            .Returns(Task.CompletedTask);
        return new AudioScreeningProducer(audio.Object, NullLogger<AudioScreeningProducer>.Instance);
    }

    private AudioScreeningProducer FailingProducer()
    {
        var audio = new Mock<IAudioExtractor>();
        audio
            .Setup(a => a.ExtractWavRangeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no decoder"));
        return new AudioScreeningProducer(audio.Object, NullLogger<AudioScreeningProducer>.Instance);
    }

    private static MediaProbeResult Probe(double durationSec, string? audioCodec = "aac") =>
        new(durationSec, 30, 1, 1920, 1080, "h264", audioCodec, 48000);

    private async Task<AudioTimelineResult> AnalyseAsync(short[] pcm, double durationSec)
    {
        string local = Path.Combine(_dir, "source.mp4");
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(local, "v");
        var producer = Producer(ToWav(pcm));
        var outcome = await producer.RunAsync(new ScreeningRun(local, Probe(durationSec)), CancellationToken.None);
        outcome.Ok.Should().BeTrue(outcome.Reason);
        return AudioTimelineReaderView.Parse(outcome.ResultJson!)!;
    }

    [Fact]
    public void The_decode_the_audio_kind_runs_carries_both_input_whitelists()
    {
        string[] args = FfmpegArgvBuilder.BuildExtractAudioArgs("/scratch/in.mp4", "/scratch/out.wav", 0, 30);

        int protocol = Array.IndexOf(args, "-protocol_whitelist");
        int format = Array.IndexOf(args, "-format_whitelist");
        protocol.Should().BeGreaterThanOrEqualTo(0);
        args[protocol + 1].Should().Be("file");
        format.Should().BeGreaterThanOrEqualTo(0);
        args[format + 1].Should().Be(UserMediaInputFormats.Whitelist);
        protocol.Should().BeLessThan(Array.IndexOf(args, "-i"));
        format.Should().BeLessThan(Array.IndexOf(args, "-i"));
    }

    [Fact]
    public async Task A_steady_music_section_is_found_as_music_with_a_steady_tempo()
    {
        AudioTimelineResult result = await AnalyseAsync(Build((30, Music(120))), 30);

        result.BinDbfs.Count.Should().Be(300);
        result.Seconds.Count.Should().Be(30);
        result.Spans.Should().Contain(sp => sp.Label == "music" && sp.StartSec >= 0 && sp.StartSec <= 7 && sp.EndSec >= 22 && sp.EndSec <= 30);
        for (int s = 8; s <= 22; s++)
            result.Seconds[s].Pulse.Should().BeGreaterThan(0, $"second {s} of the music section");

        result.Tempo.Measured.Should().BeTrue();
        result.Tempo.Bpm.Should().BeInRange(115, 125);
        result.Tempo.Confidence.Should().BeGreaterThan(0.5);
        result.Tempo.Steady.Should().BeTrue();

        result.Events.Should().NotContain(e => e.Type == "hit" || e.Type == "drop" || e.Type == "rise");
    }

    [Fact]
    public async Task The_full_layout_finds_its_spans_and_landmarks_at_the_right_times()
    {
        short[] pcm = FullLayout();
        AudioTimelineResult result = await AnalyseAsync(pcm, 53);

        result.BinDbfs.Count.Should().Be(530);
        result.Seconds.Count.Should().Be(53);

        result.Spans.Should().Contain(sp => sp.Label == "quiet" && sp.StartSec <= 0.5 && sp.EndSec >= 3.5);
        result.Spans.Should().Contain(sp => sp.Label == "music" && sp.StartSec >= 4 && sp.StartSec <= 8 && sp.EndSec >= 20 && sp.EndSec <= 24);
        result.Spans.Should().Contain(sp => sp.Label == "speech" && sp.StartSec >= 23 && sp.StartSec <= 25.5 && sp.EndSec >= 28.5 && sp.EndSec <= 31);
        for (int s = 8; s <= 18; s++)
            result.Seconds[s].Pulse.Should().BeGreaterThan(0, $"music second {s}");
        for (int s = 25; s <= 28; s++)
            result.Seconds[s].Pulse.Should().Be(0, $"speech second {s} must not be music");

        var hits = result.Events.Where(e => e.Type == "hit").ToList();
        hits.Should().Contain(e => e.TimeSec >= 33.5 && e.TimeSec <= 34.5);
        hits.Should().NotContain(e => e.TimeSec >= 4.5 && e.TimeSec <= 23.5);

        result.Events.Should().Contain(e => e.Type == "rise" && e.TimeSec >= 42 && e.TimeSec <= 46 && e.Strength == "strong" && e.Confidence >= 0.6);
        result.Events.Should().Contain(e => e.Type == "drop" && e.TimeSec >= 49.5 && e.TimeSec <= 50.5 && e.Strength == "stop");

        result.Events.Should().Contain(e => e.Type == "section" && e.TimeSec >= 3.5 && e.TimeSec <= 4.5);
        result.Events.Should().Contain(e => e.Type == "drop" && e.TimeSec >= 29.5 && e.TimeSec <= 30.5 && e.Strength == "stop");
        result.Events.Should().NotContain(e => e.Type == "section" && e.TimeSec >= 49.5 && e.TimeSec <= 50.5);

        result.Tempo.Measured.Should().BeTrue();
        result.Tempo.Bpm.Should().BeInRange(100, 135);
        if (!result.Tempo.Steady)
            result.Tempo.Reason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Pure_speech_like_sound_is_not_called_music()
    {
        AudioTimelineResult result = await AnalyseAsync(Build((12, Speech(12, 3))), 12);

        result.Spans.Should().NotContain(sp => sp.Label == "music" || sp.Label == "speech-over-music");
        result.Spans.Should().Contain(sp => sp.Label == "speech" && sp.StartSec <= 4 && sp.EndSec >= 8);
        result.Seconds.Should().OnlyContain(s => s.Pulse == 0);

        if (result.Tempo.Measured)
            result.Tempo.Steady.Should().BeFalse();
    }

    [Fact]
    public async Task A_sixty_minute_signal_stays_within_memory_and_time_bounds()
    {
        short[] pcm = Build((120, Music(120)), (3480, _ => 0f));
        var watch = Stopwatch.StartNew();
        AudioTimelineResult result = await AnalyseAsync(pcm, 3600);
        watch.Stop();

        result.BinDbfs.Count.Should().Be(36000);
        result.Seconds.Count.Should().Be(3600);
        result.Truncated.Should().BeFalse();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task A_file_without_an_audio_track_is_not_applicable()
    {
        string local = Path.Combine(_dir, "noaudio.mp4");
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(local, "v");
        var producer = new AudioScreeningProducer(new Mock<IAudioExtractor>().Object, NullLogger<AudioScreeningProducer>.Instance);

        var outcome = await producer.RunAsync(new ScreeningRun(local, Probe(10, audioCodec: null)), CancellationToken.None);

        outcome.Ok.Should().BeFalse();
        outcome.NotApplicable.Should().BeTrue();
        outcome.Reason.Should().Be(MediaAnalysisMessages.NoAudio);
        outcome.ResultJson.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_decode_fails_with_the_plain_reason()
    {
        string local = Path.Combine(_dir, "broken.mp4");
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(local, "v");

        var outcome = await FailingProducer().RunAsync(new ScreeningRun(local, Probe(10)), CancellationToken.None);

        outcome.Ok.Should().BeFalse();
        outcome.NotApplicable.Should().BeFalse();
        outcome.Reason.Should().Be(MediaAnalysisService.Generic);
    }

    [Fact]
    public async Task An_unreadable_wav_fails_instead_of_storing_garbage()
    {
        string local = Path.Combine(_dir, "badwav.mp4");
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(local, "v");
        var producer = Producer(Encoding.UTF8.GetBytes("not a riff file at all"));

        var outcome = await producer.RunAsync(new ScreeningRun(local, Probe(10)), CancellationToken.None);

        outcome.Ok.Should().BeFalse();
        outcome.Reason.Should().Be(MediaAnalysisService.Generic);
    }

    [Fact]
    public void The_audio_producer_is_registered_and_the_readers_are_found()
    {
        ScreeningHandlers.TypesOf<IScreeningProducer>(typeof(IScreeningProducer).Assembly)
            .Should().Contain(typeof(AudioScreeningProducer));

        IScreeningKindReader? hosted = ScreeningKindReaders.Find("audio");
        hosted.Should().NotBeNull();
        hosted!.Kind.Should().Be(MediaAnalysisKinds.Audio);
    }

    [Fact]
    public void The_audio_decode_carries_the_same_input_whitelists_as_the_other_passes()
    {
        string[] argv = FfmpegArgvBuilder.BuildExtractAudioArgs("/scratch/source.mp4", "/scratch/a.wav", 0, 93.21);

        UserMediaInputHardeningTests.AssertEveryFileInputGuarded(argv);
    }

    [Fact]
    public void An_unmeasured_tempo_is_stated_not_failed()
    {
        var input = FixedInput(null);
        AudioTimelineResult result = AudioTimelineAnalysis.Build(input);

        result.Tempo.Measured.Should().BeFalse();
        result.Tempo.Reason.Should().NotBeNullOrWhiteSpace();
        result.Tempo.Bpm.Should().BeNull();
    }

    [Fact]
    public void The_reader_view_pages_the_window_and_keeps_the_shared_order()
    {
        AudioTimelineResult result = AudioTimelineAnalysis.Build(FixedInput(SteadyTempo));

        IReadOnlyList<JsonElement> all = AudioTimelineReaderView.Items(result, double.NegativeInfinity, double.PositiveInfinity);
        all.Count.Should().Be(60 + 2 + 2 + 1);
        all[0].GetProperty("t").GetDouble().Should().Be(0.25);
        all[0].GetProperty("db").Should().NotBeNull();
        all[60].GetProperty("label").GetString().Should().Be("quiet");
        all[61].GetProperty("label").GetString().Should().Be("music");
        all[62].GetProperty("type").GetString().Should().Be("section");
        all[63].GetProperty("type").GetString().Should().Be("hit");
        all[64].GetProperty("measured").GetBoolean().Should().BeTrue();

        IReadOnlyList<JsonElement> page = AudioTimelineReaderView.Items(result, 4, 8);
        page.Count.Should().Be(8 + 1 + 2 + 1);
        page.Where(p => p.TryGetProperty("t", out _))
            .Select(p => p.GetProperty("t").GetDouble())
            .Should().BeEquivalentTo(Enumerable.Range(0, 8).Select(i => 4.0 + i * 0.5 + 0.25));
    }

    [Fact]
    public void A_row_from_an_older_version_is_not_current_and_a_non_finite_row_is_incomplete()
    {
        AudioTimelineResult current = AudioTimelineAnalysis.Build(FixedInput(SteadyTempo));
        AudioTimelineReaderView.IsCurrent(current).Should().BeTrue();
        AudioTimelineReaderView.IsComplete(current).Should().BeTrue();

        AudioTimelineResult stale = current with { Version = 0 };
        AudioTimelineReaderView.IsCurrent(stale).Should().BeFalse();

        AudioTimelineResult broken = current with { BinDbfs = current.BinDbfs.Take(5).Concat(new[] { double.NaN }).Concat(current.BinDbfs.Skip(6)).ToList() };
        AudioTimelineReaderView.IsComplete(broken).Should().BeFalse();
    }

    [Fact]
    public async Task The_hosted_reader_answers_the_honesty_states_and_the_item_shape()
    {
        var world = new World();
        MediaAnalysisReader reader = world.ScreeningReader;
        string mediaRef = world.MediaRef;
        var query = new MediaAnalysisQuery(mediaRef, MediaAnalysisKinds.Audio);

        MediaAnalysisAnswer notAnalysed = await reader.GetMediaAnalysisAsync(world.ProjectId, query);
        notAnalysed.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        notAnalysed.NextStep!.Kind.Should().Be(MediaAnalysisKinds.Audio);
        notAnalysed.NextStep.Cost.Should().Be(AnalysisCost.Free);

        world.Seed(MediaAnalysisKinds.Audio, MediaAnalysisStates.Queued);
        (await reader.GetMediaAnalysisAsync(world.ProjectId, query)).Status.Should().Be(AnalysisAnswerStatus.Working);

        world.Seed(MediaAnalysisKinds.Audio, MediaAnalysisStates.Failed, reason: "The decoder stopped.");
        MediaAnalysisAnswer failed = await reader.GetMediaAnalysisAsync(world.ProjectId, query);
        failed.Status.Should().Be(AnalysisAnswerStatus.Failed);
        failed.Note.Should().Be("The decoder stopped.");

        world.Seed(MediaAnalysisKinds.Audio, MediaAnalysisStates.NotApplicable, reason: MediaAnalysisMessages.NoAudio);
        (await reader.GetMediaAnalysisAsync(world.ProjectId, query)).Status.Should().Be(AnalysisAnswerStatus.NotApplicable);

        world.SeedReady(MediaAnalysisKinds.Audio, FixedRowJson());
        MediaAnalysisAnswer ready = await reader.GetMediaAnalysisAsync(world.ProjectId, query with { Limit = 200 });
        ready.Status.Should().Be(AnalysisAnswerStatus.Ready);
        ready.Note.Should().BeNull();
        ready.Items!.Count.Should().Be(60 + 2 + 2 + 1);
        ready.Items[0].GetProperty("t").GetDouble().Should().Be(0.25);
        ready.Items[^1].GetProperty("measured").GetBoolean().Should().BeTrue();

        MediaAnalysisAnswer capped = await reader.GetMediaAnalysisAsync(world.ProjectId, query);
        capped.Items!.Count.Should().Be(50);
        capped.Truncated.Should().BeTrue();

        MediaAnalysisAnswer paged = await reader.GetMediaAnalysisAsync(
            world.ProjectId, query with { Limit = 3, Cursor = "10" });
        paged.Items!.Count.Should().Be(3);
        paged.Truncated.Should().BeTrue();
        paged.NextCursor.Should().Be("13");

        MediaAnalysisAnswer windowed = await reader.GetMediaAnalysisAsync(
            world.ProjectId, query with { FromSec = 4, ToSec = 8 });
        windowed.Items!.Count.Should().Be(12);

        world.SeedReady(MediaAnalysisKinds.Audio, StaleRowJson());
        MediaAnalysisAnswer degraded = await reader.GetMediaAnalysisAsync(world.ProjectId, query);
        degraded.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        degraded.Note.Should().Contain("older detector");

        world.SeedReady(MediaAnalysisKinds.Audio, "not json at all");
        (await reader.GetMediaAnalysisAsync(world.ProjectId, query)).Status.Should().Be(AnalysisAnswerStatus.Degraded);

        MediaAnalysisAnswer foreign = await reader.GetMediaAnalysisAsync(
            world.ForeignProjectId, new MediaAnalysisQuery(world.ForeignMediaRef, MediaAnalysisKinds.Audio));
        foreign.Status.Should().Be(AnalysisAnswerStatus.NotFound);

        world.Dispose();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"spans\":null,\"events\":null,\"tempo\":null,\"binDbfs\":null,\"seconds\":null}")]
    [InlineData("{\"spans\":[null],\"events\":[null],\"tempo\":{},\"binDbfs\":[],\"seconds\":[]}")]
    [InlineData("null")]
    public async Task The_hosted_reader_answers_a_wrong_shape_row_degraded_with_the_named_code(string json)
    {
        using var world = new World();
        world.SeedReady(MediaAnalysisKinds.Audio, json);

        MediaAnalysisAnswer answer = await world.ScreeningReader.GetMediaAnalysisAsync(world.ProjectId, new MediaAnalysisQuery(world.MediaRef, MediaAnalysisKinds.Audio));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Code.Should().Be("audio_result_unreadable");
    }

    [Fact]
    public async Task A_project_under_an_output_hold_gets_unavailable_for_the_audio_kind()
    {
        using var world = new World();
        world.SeedReady(MediaAnalysisKinds.Audio, FixedRowJson());
        world.Db.Projects.Single(p => p.Id == world.ProjectId).CsamOutputHoldAt = DateTime.UtcNow.AddHours(1);
        world.Db.SaveChanges();

        MediaAnalysisAnswer answer = await world.ScreeningReader.GetMediaAnalysisAsync(world.ProjectId, new MediaAnalysisQuery(world.MediaRef, MediaAnalysisKinds.Audio));

        answer.Status.Should().Be(AnalysisAnswerStatus.Unavailable);
        answer.Items.Should().BeNull();
    }

    private sealed class World : IDisposable
    {
        public InferenceApiDbContext Db { get; }
        public Guid ProjectId { get; }
        public string MediaRef { get; }
        public Guid ForeignProjectId { get; }
        public string ForeignMediaRef { get; }
        public MediaAnalysisReader ScreeningReader { get; }
        private readonly Guid _organizationId;

        public World()
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"audio-timeline-readers-{Guid.NewGuid()}")
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            Db = new(options);
            Guid ownerId = Guid.NewGuid();
            _organizationId = TestTenancy.OrgOf(ownerId);
            ProjectId = NewProject(_organizationId, ownerId);
            ProjectFile file = AddFile(ProjectId);
            Db.SaveChanges();
            MediaRef = $"file:{file.Id}";

            Guid foreignOwner = Guid.NewGuid();
            ForeignProjectId = NewProject(TestTenancy.OrgOf(foreignOwner), foreignOwner);
            ProjectFile foreignFile = AddFile(ForeignProjectId);
            Db.SaveChanges();
            ForeignMediaRef = $"file:{foreignFile.Id}";

            Mock<ICurrentUser> user = new();
            user.SetupGet(u => u.UserId).Returns(ownerId);
            user.SetupGet(u => u.OrganizationId).Returns(_organizationId);
            user.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Owner);
            user.SetupGet(u => u.Email).Returns("owner@example.com");
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            IProjectAccessService access = TestTenancy.Access(Db, user.Object);
            ScreeningReader = new(Db, access, Options.Create(new ScreeningOptions { Enabled = true }));
        }

        private Guid NewProject(Guid organizationId, Guid ownerId)
        {
            Guid id = Guid.NewGuid();
            Db.Projects.Add(new Project
            {
                Id = id,
                Name = "P",
                OwnerId = ownerId,
                OrganizationId = organizationId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            return id;
        }

        private ProjectFile AddFile(Guid projectId)
        {
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                OriginalFileName = "clip.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{projectId}/userFiles/clip.mp4",
                StorageBucket = "b",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            Db.ProjectFiles.Add(file);
            Db.MediaDerivatives.Add(new MediaDerivative
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                SourceProjectFileId = file.Id,
                SourceKind = MediaSourceKind.ProjectFile,
                SourceStorageKey = file.StorageKey,
                CacheKey = Guid.NewGuid().ToString("N"),
                Kind = MediaDerivativeKind.Thumbnail,
                StorageKey = "x",
                StorageBucket = "b",
                SourceProbeJson = new MediaSourceProbe(90, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
            });
            return file;
        }

        public void SeedReady(string kind, string resultJson)
        {
            MediaAnalysisResult result = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Digest = Guid.NewGuid().ToString("N"),
                Kind = kind,
                Language = string.Empty,
                ResultJson = resultJson,
                SummaryJson = "{}",
                CreatedAt = DateTime.UtcNow
            };
            Db.MediaAnalysisResults.Add(result);
            Seed(kind, MediaAnalysisStates.Ready, result);
        }

        public void Seed(string kind, string state, MediaAnalysisResult? result = null, string? reason = null)
        {
            DateTime now = DateTime.UtcNow;
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = _organizationId,
                MediaRef = MediaRef,
                Kind = kind,
                Language = string.Empty,
                State = state,
                Reason = reason,
                ResultId = result?.Id,
                CreatedAt = now,
                UpdatedAt = now
            });
            Db.SaveChanges();
        }

        public void Dispose()
        {
            Db.Dispose();
        }
    }

    private static AudioTimelineTempo SteadyTempo => new(true, 120, 0.9, true, "medium", null);

    private static AudioTimelineInput FixedInput(AudioTimelineTempo? tempo) => new(
        Enumerable.Range(0, 300).Select(i => new AudioTimelineBin(i < 40 ? -96.0 : -20.0, 0.0)).ToList(),
        Enumerable.Range(0, 30).Select(_ => 0.0).ToList(),
        Enumerable.Range(0, 30).Select(_ => 0.0).ToList(),
        new[] { (7.0, 0.8) },
        30,
        30,
        false,
        10 * Math.Log10(SpectralFluxBeatDetector.SilenceRms * SpectralFluxBeatDetector.SilenceRms),
        tempo);

    private static string FixedRowJson() => MediaAnalysisJson.Serialize(AudioTimelineAnalysis.Build(FixedInput(SteadyTempo)));

    private static string StaleRowJson()
    {
        AudioTimelineResult current = AudioTimelineAnalysis.Build(FixedInput(SteadyTempo));
        return MediaAnalysisJson.Serialize(current with { Version = 0 });
    }

    private const int Rate = 16000;

    private static short[] Build(params (double Seconds, Func<double, float> F)[] segments)
    {
        int total = 0;
        foreach ((double seconds, _) in segments)
            total += (int)Math.Round(seconds * Rate);
        short[] pcm = new short[total];
        int at = 0;
        foreach ((double seconds, Func<double, float> f) in segments)
        {
            int n = (int)Math.Round(seconds * Rate);
            for (int i = 0; i < n; i++)
            {
                float value = f(i / (double)Rate);
                pcm[at + i] = (short)(int)Math.Round(Math.Clamp(value, -1f, 1f) * 32767);
            }

            at += n;
        }

        return pcm;
    }

    private static byte[] ToWav(short[] pcm)
    {
        int dataLength = pcm.Length * 2;
        byte[] wav = new byte[44 + dataLength];
        void Text(long at, string s)
        {
            for (int i = 0; i < s.Length; i++)
                wav[at + i] = (byte)s[i];
        }

        void U32(long at, int value) => System.Buffer.BlockCopy(BitConverter.GetBytes(value), 0, wav, (int)at, 4);
        Text(0, "RIFF");
        U32(4, 36 + dataLength);
        Text(8, "WAVE");
        Text(12, "fmt ");
        U32(16, 16);
        wav[20] = 1;
        wav[22] = 1;
        U32(24, Rate);
        U32(28, Rate * 2);
        wav[32] = 2;
        wav[34] = 16;
        Text(36, "data");
        U32(40, dataLength);
        for (int i = 0; i < pcm.Length; i++)
        {
            wav[44 + i * 2] = (byte)(pcm[i] & 0xFF);
            wav[44 + i * 2 + 1] = (byte)((pcm[i] >> 8) & 0xFF);
        }

        return wav;
    }

    private static Func<double, float> Music(double bpm = 120)
    {
        double beat = 60.0 / bpm;
        return t =>
        {
            double env = Math.Exp(-(t % beat) * 25.0);
            float pad = 0.16f * (float)Math.Sin(2 * Math.PI * 110 * t)
                        + 0.08f * (float)Math.Sin(2 * Math.PI * 220 * t + 0.7);
            float kick = 0.30f * (float)Math.Sin(2 * Math.PI * 60 * t) * (float)env
                       + 0.20f * (float)Math.Sin(2 * Math.PI * 180 * t) * (float)env;
            return pad + kick;
        };
    }

    private static (double Start, double End, float Amp, double F1, double F2)[] Syllables(double seconds, int seed)
    {
        var rng = new Random(seed);
        List<(double, double, float, double, double)> list = [];
        double t = 0.03;
        while (t < seconds - 0.1)
        {
            double dur = 0.06 + rng.NextDouble() * 0.07;
            double gap = 0.05 + rng.NextDouble() * 0.12;
            list.Add((t, Math.Min(t + dur, seconds), 0.20f + (float)(rng.NextDouble() * 0.25), 120 + rng.NextDouble() * 80, 2600 + rng.NextDouble() * 800));
            t += dur + gap;
        }

        return list.ToArray();
    }

    private static Func<double, float> Speech(double seconds, int seed)
    {
        (double Start, double End, float Amp, double F1, double F2)[] syllables = Syllables(seconds, seed);
        return t =>
        {
            foreach ((double start, double end, float amp, double f1, double f2) in syllables)
            {
                if (t >= start && t < end)
                {
                    double edge = Math.Min(1, Math.Min((t - start) / 0.004, (end - t) / 0.004));
                    return amp * (float)(edge * (0.6 * Math.Sin(2 * Math.PI * f1 * t) + 0.4 * Math.Sin(2 * Math.PI * f2 * t)));
                }
            }

            return 0;
        };
    }

    private static Func<double, float> Tone(double hz, double db)
    {
        double amp = Math.Pow(10, db / 20.0);
        return t => (float)(amp * Math.Sin(2 * Math.PI * hz * t));
    }

    private static Func<double, float> Ramp(double fromDb, double toDb, double seconds)
    {
        double a0 = Math.Pow(10, fromDb / 20.0);
        double a1 = Math.Pow(10, toDb / 20.0);
        return t =>
        {
            double amp = a0 + (a1 - a0) * Math.Clamp(t / seconds, 0, 1);
            return (float)(amp * Math.Sin(2 * Math.PI * 180 * t));
        };
    }

    private static Func<double, float> NoiseBurst(double seconds, double amp, int seed)
    {
        var rng = new Random(seed);
        float[] values = new float[(int)(seconds * Rate)];
        for (int i = 0; i < values.Length; i++)
            values[i] = (float)((rng.NextDouble() * 2 - 1) * amp);
        return t => t * Rate < values.Length ? values[(int)(t * Rate)] : 0f;
    }

    private const int SpanRate = 16000;

    private static float[] Chord(double seconds, float amplitude)
    {
        float[] samples = new float[(int)(seconds * SpanRate)];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / (double)SpanRate;
            samples[i] = amplitude * (float)(Math.Sin(2 * Math.PI * 220 * t) + Math.Sin(2 * Math.PI * 277.2 * t) + Math.Sin(2 * Math.PI * 330 * t));
        }

        return samples;
    }

    private static (float[] Samples, List<AudioWordTime> Words) Bursts(double seconds, float amplitude, double startSec)
    {
        float[] samples = new float[(int)(seconds * SpanRate)];
        List<AudioWordTime> words = [];
        var random = new Random(5);
        for (double t = startSec; t + 0.2 < seconds; t += 0.32)
        {
            words.Add(new(t, t + 0.2));
            for (int i = (int)(t * SpanRate); i < (int)((t + 0.2) * SpanRate); i++)
                samples[i] = amplitude * (float)(random.NextDouble() * 2 - 1);
        }

        return (samples, words);
    }

    [Fact]
    public void An_empty_transcript_does_not_make_speech_not_speech_at_full_confidence()
    {
        (float[] samples, _) = Bursts(20, 0.3f, 1);

        AudioSpanAnalysis.Tracks tracks = Spans(samples, []);

        tracks.Evidence.Should().Be(AudioSpanAnalysis.MixedEvidence);
        tracks.Confidence.Should().OnlyContain(c => c <= AudioSpanAnalysis.LowConfidence + 1e-9 || c < 1.0);
        tracks.Confidence.Should().NotContain(1.0);
    }

    [Fact]
    public void A_transcript_covering_only_the_first_half_falls_back_to_acoustics_for_the_rest_with_lower_confidence()
    {
        (float[] samples, List<AudioWordTime> words) = Bursts(20, 0.3f, 1);
        List<AudioWordTime> firstHalf = words.Where(w => w.EndSec <= 10).ToList();

        AudioSpanAnalysis.Tracks tracks = Spans(samples, firstHalf);

        tracks.Evidence.Should().Be(AudioSpanAnalysis.MixedEvidence);
        tracks.Labels.Skip(14).Should().Contain("speech");
        tracks.Confidence.Skip(14).Should().OnlyContain(c => c <= AudioSpanAnalysis.LowConfidence + 1e-9);
    }

    private static float[] Mix(float[] a, float[] b) => a.Select((v, i) => v + b[i]).ToArray();

    private static double[] LevelPerSecond(float[] samples)
    {
        int seconds = samples.Length / SpanRate;
        double[] level = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double sum = 0;
            for (int i = s * SpanRate; i < (s + 1) * SpanRate; i++)
                sum += samples[i] * samples[i];
            level[s] = 10 * Math.Log10(Math.Max(sum / SpanRate, 1e-12));
        }

        return level;
    }

    private static AudioSpanAnalysis.Tracks Spans(float[] samples, List<AudioWordTime>? words) =>
        AudioSpanAnalysis.Analyse(new AudioSpanInput(samples, SpanRate, words), samples.Length / SpanRate, AudioTimelineAnalysis.CurrentFloorForTests, LevelPerSecond(samples));

    private static int Count(AudioSpanAnalysis.Tracks tracks, string label, int from, int to) =>
        Enumerable.Range(from, to - from).Count(s => tracks.Labels[s] == label);

    [Fact]
    public void A_chord_bed_under_word_bursts_is_speech_over_music_with_word_times()
    {
        (float[] speech, List<AudioWordTime> words) = Bursts(30, 0.2f, 5);
        float[] mix = Mix(Chord(30, 0.015f), speech);

        var tracks = Spans(mix, words);

        tracks.Evidence.Should().Be("transcript");
        Count(tracks, "music", 0, 4).Should().BeGreaterThanOrEqualTo(3);
        Count(tracks, "speech-over-music", 7, 28).Should().BeGreaterThanOrEqualTo(20);
        tracks.Labels.Should().NotContain("other");
    }

    [Fact]
    public void A_chord_bed_under_word_bursts_is_speech_over_music_without_word_times()
    {
        (float[] speech, _) = Bursts(30, 0.2f, 5);
        float[] mix = Mix(Chord(30, 0.015f), speech);

        var tracks = Spans(mix, null);

        tracks.Evidence.Should().Be("acoustic");
        Count(tracks, "speech-over-music", 8, 28).Should().BeGreaterThanOrEqualTo(17);
        Count(tracks, "music", 0, 4).Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void The_bed_alone_is_music_the_bursts_alone_are_speech_and_silence_is_quiet()
    {
        (float[] speech, List<AudioWordTime> words) = Bursts(20, 0.2f, 1);

        Count(Spans(Chord(20, 0.015f), null), "music", 1, 19).Should().Be(18);
        Count(Spans(speech, words), "speech", 3, 18).Should().BeGreaterThanOrEqualTo(14);
        Count(Spans(speech, null), "speech", 3, 18).Should().BeGreaterThanOrEqualTo(12);
        Spans(new float[20 * SpanRate], null).Labels.Should().OnlyContain(l => l == "quiet");
    }

    [Fact]
    public void Adding_a_bed_under_speech_never_removes_the_speech_span()
    {
        (float[] speech, List<AudioWordTime> words) = Bursts(30, 0.2f, 5);
        var bare = Spans(speech, words);
        var bedded = Spans(Mix(Chord(30, 0.015f), speech), words);

        for (int s = 0; s < 30; s++)
        {
            if (bare.Labels[s] == "speech")
                bedded.Labels[s].Should().BeOneOf("speech", "speech-over-music");
        }
    }

    [Fact]
    public void No_label_run_is_shorter_than_two_seconds_inside_the_file()
    {
        (float[] speech, List<AudioWordTime> words) = Bursts(30, 0.2f, 5);
        var tracks = Spans(Mix(Chord(30, 0.015f), speech), words);

        var spans = AudioTimelineAnalysis.Spans(tracks, 30);

        spans.Skip(1).SkipLast(1).Should().OnlyContain(sp => sp.EndSec - sp.StartSec >= 2);
    }

    [Fact]
    public void Stored_transcript_word_times_are_read_from_the_stored_payload()
    {
        var words = AudioScreeningProducer.ParseWordTimes("{\"words\":[{\"text\":\"a\",\"startSec\":1.5,\"endSec\":2.0},{\"text\":\"b\",\"startSec\":2.1,\"endSec\":2.4}]}");

        words.Should().BeEquivalentTo([new AudioWordTime(1.5, 2.0), new AudioWordTime(2.1, 2.4)]);
        AudioScreeningProducer.ParseWordTimes("not json").Should().BeNull();
    }

    private static short[] FullLayout() => Build(
        (4.0, _ => 0f),
        (20.0, Music(120)),
        (6.0, Speech(6.0, 7)),
        (4.0, _ => 0f),
        (0.3, NoiseBurst(0.3, 0.05, 11)),
        (1.7, _ => 0f),
        (1.5, Tone(180, -34)),
        (10.0, Ramp(-34, -16, 10.0)),
        (2.5, Tone(180, -16)),
        (3.0, _ => 0f));
}
