using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TranscriptionPassTests : IAsyncLifetime
{
    private static readonly string Key = string.Concat("not-a-real", "-key-for-tests");
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-transcription-pass-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_base);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_base, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Without_settings_the_transcript_pass_names_the_missing_configuration()
    {
        var passes = new MediaAnalysisFootagePasses(null, Path.Combine(_base, "scratch"));

        var outcome = await passes.RunAsync(Path.Combine(_base, "none.wav"), "{}", FootageKinds.Transcript, CancellationToken.None);

        outcome.ErrorCode.Should().Be(FootageErrorCodes.TranscriptionNotConfigured);
        outcome.Json.Should().BeNull();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_short_clip_is_sent_once_with_the_key_and_model_and_stored_with_measured_words()
    {
        await using var provider = await FakeTranscriptionProvider.StartAsync();
        var clip = await SineAsync("short.wav", 6);
        var passes = Passes(provider, "whisper-2");

        var outcome = await passes.RunAsync(clip, "{}", FootageKinds.Transcript, CancellationToken.None);

        outcome.ErrorCode.Should().BeNull();
        var request = provider.Requests.Should().ContainSingle().Subject;
        request.Authorization.Should().Be("Bearer " + Key);
        request.Model.Should().Be("whisper-2");
        var stored = JsonSerializer.Deserialize<AnalysisTranscriptResult>(outcome.Json!, MediaAnalysisJson.Options)!;
        stored.Words.Select(w => w.Text).Should().Equal("hello", "world");
        stored.Words.Should().OnlyContain(w => !w.Estimated);
        stored.Words[0].StartSec.Should().Be(1.0);
        stored.Words[0].Confidence.Should().Be(0.9);
        stored.Words[1].Confidence.Should().BeNull();
        outcome.Json.Should().NotContain(Key);
        Directory.GetFiles(Path.Combine(_base, "scratch"), "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_long_clip_is_cut_into_chunks_and_each_chunk_s_words_are_moved_to_absolute_time()
    {
        await using var provider = await FakeTranscriptionProvider.StartAsync();
        var clip = await SineAsync("long.wav", 400);
        var passes = Passes(provider, null);

        var outcome = await passes.RunAsync(clip, "{}", FootageKinds.Transcript, CancellationToken.None);

        outcome.ErrorCode.Should().BeNull();
        provider.Requests.Count.Should().BeGreaterThan(1);
        provider.Requests.Should().OnlyContain(r => r.Model == "whisper-1" && r.AudioBytes < 6_000_000);
        var words = JsonSerializer.Deserialize<AnalysisTranscriptResult>(outcome.Json!, MediaAnalysisJson.Options)!.Words;
        words.Count.Should().Be(provider.Requests.Count * 2);
        words.Select(w => w.StartSec).Should().BeInAscendingOrder();
        words.Where(w => w.Text == "hello").Select(w => w.StartSec).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        words.Where(w => w.Text == "hello").Last().StartSec.Should().BeGreaterThan(250);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_provider_failure_is_a_failed_pass_and_never_repeats_the_key_or_the_provider_message()
    {
        await using var provider = await FakeTranscriptionProvider.StartAsync(_ => (401, $"{{\"error\":\"bad key {Key}\"}}"));
        var clip = await SineAsync("fail.wav", 3);
        var passes = Passes(provider, null);

        var outcome = await passes.RunAsync(clip, "{}", FootageKinds.Transcript, CancellationToken.None);

        outcome.ErrorCode.Should().Be(FootageErrorCodes.PassFailed);
        outcome.Json.Should().BeNull();
        outcome.ToString().Should().NotContain(Key);
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task A_redirect_is_a_failed_pass_and_the_target_is_never_called()
    {
        await using var target = await FakeTranscriptionProvider.StartAsync();
        await using var provider = await FakeTranscriptionProvider.StartAsync(_ => (307, target.Endpoint + "/audio/transcriptions"));
        var clip = await SineAsync("redirect.wav", 3);

        var outcome = await Passes(provider, null).RunAsync(clip, "{}", FootageKinds.Transcript, CancellationToken.None);

        outcome.ErrorCode.Should().Be(FootageErrorCodes.PassFailed);
        target.Requests.Should().BeEmpty();
        provider.Requests.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.7")]
    [InlineData("169.254.169.254")]
    [InlineData("127.0.0.1")]
    [InlineData("fd00::1")]
    public async Task A_public_name_that_resolves_to_an_internal_address_is_refused_at_connect_time(string resolved)
    {
        var settings = TranscriptionSettings.Create("https://provider.example.test/v1", null, Key);
        var client = new OwnKeyTranscriptionClient(settings, (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse(resolved) }));

        var attempt = async () => await client.TranscribeAsync(new MemoryStream([1, 2, 3]), "a.wav", null, true, CancellationToken.None);

        (await attempt.Should().ThrowAsync<HttpRequestException>()).Which.ToString().Should().Contain("transcription_endpoint_internal").And.NotContain(Key);
    }

    private MediaAnalysisFootagePasses Passes(FakeTranscriptionProvider provider, string? model) =>
        new(null, Path.Combine(_base, "scratch"), transcription: TranscriptionSettings.Create(provider.Endpoint, model, Key));

    private async Task<string> SineAsync(string name, int seconds)
    {
        var path = Path.Combine(_base, name);
        var info = new System.Diagnostics.ProcessStartInfo("ffmpeg");
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}", "-y", path })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0);
        return path;
    }
}
