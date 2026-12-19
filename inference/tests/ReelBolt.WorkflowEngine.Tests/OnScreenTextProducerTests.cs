using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public sealed class OnScreenTextProducerTests : IDisposable
{
    private static readonly Guid Org = Guid.NewGuid();
    private static readonly Guid ProviderId = Guid.NewGuid();
    private readonly string _directory = TextClips.NewScratch();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ResolvedInferenceProvider Provider(string model = "vision-1") =>
        new(ProviderId, "p", default, "https://example.invalid", model, "k", 30);

    private static IInferenceProviderResolver Resolver(ResolvedInferenceProvider? provider)
    {
        Mock<IInferenceProviderResolver> mock = new();
        mock.Setup(r => r.ResolveVisionAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(provider);
        return mock.Object;
    }

    private static TextReadGrant Grant(int held = 20, bool holdTaken = true, Guid? organization = null) =>
        new(new ShotCaptionRun(organization ?? Org, Org, new ShotCaptionPricing(true, holdTaken, ProviderId, "vision-1", true)), held);

    private static MediaProbeResult Probe(double duration = 6) =>
        new(duration, 25, 1, 1280, 720, "h264", null, null);

    private static string AnswerFor(string prompt, Func<int, string?>? textOf = null)
    {
        System.Text.RegularExpressions.Match range = Regex.Match(prompt, @"\((\d+) to (\d+)\)");
        int first = int.Parse(range.Groups[1].Value);
        int last = int.Parse(range.Groups[2].Value);
        IEnumerable<object> crops = Enumerable.Range(first, last - first + 1).Select(n =>
        {
            string? text = textOf is null ? $"line {n}" : textOf(n);
            return text is null
                ? new { n, text = (string?)null, role = "unreadable", confidence = (double?)null }
                : new { n, text = (string?)text, role = "caption", confidence = (double?)0.9 };
        });
        return JsonSerializer.Serialize(new { crops });
    }

    private async Task<MediaAnalysisKindOutcome> RunAsync(
        string path, FakeSheetReader reader, TextReadGrant? grant, IInferenceProviderResolver? providers = null, MediaProbeResult? probe = null)
    {
        MediaProbeResult source = probe ?? await TextClips.ProbeAsync(path);
        return await TextClips.Producer(reader, providers ?? Resolver(Provider())).RunAsync(new ScreeningRun(path, source), grant ?? Grant(), CancellationToken.None);
    }

    private static readonly string[] Words =
    [
        "so we begin here", "and then it moves on", "until the next one", "this is another line", "and the last caption",
        "waves crash on rocks", "morning light again", "quiet streets wake up", "we walk toward home", "the end of day"
    ];

    private string Captions(int count) => TextClips.Make(_directory, "captions" + count, TextClips.Moving, 20 * count + 30,
        Enumerable.Range(0, count).Select(i => new TextOverlay(Words[i % Words.Length], 10 + 20 * i, 29 + 20 * i, "(w-text_w)/2", "h-140")).ToArray());

    [Fact]
    public async Task A_run_with_nothing_priced_is_refused_before_anything_is_decoded_or_asked()
    {
        FakeSheetReader reader = new();

        MediaAnalysisKindOutcome outcome = await TextClips.Producer(reader, Resolver(Provider()))
            .RunAsync(new ScreeningRun(Path.Combine(_directory, "missing.mp4"), Probe()), CancellationToken.None);

        outcome.Ok.Should().BeFalse();
        outcome.Reason.Should().Be(OnScreenTextProducer.RefusedNotPriced);
        reader.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_gate_refuses_by_name_before_the_model_is_asked()
    {
        FakeSheetReader reader = new();
        string path = Path.Combine(_directory, "missing.mp4");

        (await RunAsync(path, reader, Grant(), Resolver(null), Probe())).Reason.Should().Be(OnScreenTextProducer.NoVisionProvider);
        (await RunAsync(path, reader, Grant(), Resolver(Provider("other")), Probe())).Reason.Should().Be(OnScreenTextProducer.RefusedProviderChanged);
        (await RunAsync(path, reader, Grant(holdTaken: false), null, Probe())).Reason.Should().Be(OnScreenTextProducer.RefusedUnheld);
        (await RunAsync(path, reader, Grant(organization: Guid.Empty), null, Probe())).Reason.Should().Be(OnScreenTextProducer.RefusedNoOrganization);
        (await RunAsync(path, reader, Grant(held: 0), null, Probe())).Reason.Should().Be(OnScreenTextProducer.RefusedNoCalls);
        (await RunAsync(path, reader, Grant(), null, Probe(OnScreenTextProducer.MaxSourceSeconds + 1))).Reason.Should().Be(OnScreenTextCodes.SourceTooLong);
        reader.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_with_no_picture_is_not_applicable_and_costs_nothing()
    {
        MediaAnalysisKindOutcome outcome = await RunAsync("none.m4a", new FakeSheetReader(), Grant(), null, new MediaProbeResult(6, 0, 1, 0, 0, null, "aac", 44100));

        outcome.NotApplicable.Should().BeTrue();
        outcome.Ok.Should().BeFalse();
    }

    [TextClipFact]
    public async Task Captions_are_read_from_one_numbered_sheet_and_stored_in_time_order_with_frames_and_roles()
    {
        string path = Captions(5);
        FakeSheetReader reader = new((_, prompt) => AnswerFor(prompt, n => n == 2 ? null : $"line {n}"));

        MediaAnalysisKindOutcome outcome = await RunAsync(path, reader, Grant());

        outcome.Ok.Should().BeTrue(outcome.Reason);
        reader.Calls.Should().HaveCount(1);
        reader.Calls[0].Jpeg.Take(2).Should().Equal(0xFF, 0xD8);
        reader.Calls[0].Prompt.Should().Contain("(1 to 5)").And.Contain("do not translate");
        AnalysisTextResult result = JsonSerializer.Deserialize<AnalysisTextResult>(outcome.ResultJson!, MediaAnalysisJson.Options)!;
        result.Items.Select(i => (i.Id, i.StartFrame, i.EndFrame, i.PrecisionFrames, i.Role, i.Text)).Should().Equal(
            ("x1", 10, 29, 1, "caption", "line 1"), ("x2", 30, 49, 1, "unreadable", null), ("x3", 50, 69, 1, "caption", "line 3"),
            ("x4", 70, 89, 1, "caption", "line 4"), ("x5", 90, 109, 1, "caption", "line 5"));
        result.Items.Should().OnlyContain(i => i.ReadFrom == "vis");
        result.Summary.Should().Match<AnalysisTextSummary>(s => s.Segments == 5 && s.Read == 5 && s.NotRead == 0 && s.Unreadable == 1 && s.BurnedInCaptions == "yes" && s.CaptionBand != null);
    }

    [TextClipFact]
    public async Task Calls_held_cap_the_sheets_and_the_rest_is_reported_as_not_read_never_dropped()
    {
        string path = Captions(10);
        FakeSheetReader reader = new((_, prompt) => AnswerFor(prompt));

        MediaAnalysisKindOutcome outcome = await RunAsync(path, reader, Grant(held: 1));

        reader.Calls.Should().HaveCount(1);
        AnalysisTextResult result = JsonSerializer.Deserialize<AnalysisTextResult>(outcome.ResultJson!, MediaAnalysisJson.Options)!;
        result.Summary.Segments.Should().Be(10);
        result.Summary.Read.Should().Be(8);
        result.Summary.NotRead.Should().Be(2);
        result.Summary.NotReadRanges.Should().ContainSingle().Which.Should().Match<AnalysisTextNotRead>(r => r.Segments == 2 && r.StartFrame == 170 && r.EndFrame == 209);
    }

    [TextClipFact]
    public async Task A_clip_without_text_is_measured_none_and_asks_no_model()
    {
        string path = TextClips.Make(_directory, "plain", TextClips.Moving, 100);
        FakeSheetReader reader = new();

        MediaAnalysisKindOutcome outcome = await RunAsync(path, reader, Grant());

        outcome.Ok.Should().BeTrue(outcome.Reason);
        reader.Calls.Should().BeEmpty();
        AnalysisTextResult result = JsonSerializer.Deserialize<AnalysisTextResult>(outcome.ResultJson!, MediaAnalysisJson.Options)!;
        result.Items.Should().BeEmpty();
        result.Summary.Measured.Should().Be("none");
        result.Summary.BurnedInCaptions.Should().Be("no");
    }

    [TextClipFact]
    public async Task A_model_that_answers_nothing_stores_nothing()
    {
        string path = Captions(3);
        FakeSheetReader reader = new((_, _) => "I cannot help with that");

        MediaAnalysisKindOutcome outcome = await RunAsync(path, reader, Grant());

        outcome.Ok.Should().BeFalse();
        outcome.Reason.Should().Be(OnScreenTextCodes.NoReading);
    }
}
