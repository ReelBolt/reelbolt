using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TransitionsReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-transitions-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly Guid _projectId;

    public TransitionsReaderTests()
    {
        _store = new LocalStore(_root);
        _projectId = _store.UpsertProject("trip", Path.Combine(_root, "trip")).Id;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static string Stored() => TransitionsResultBuilder.Serialize(TransitionsResultBuilder.Build(
        new TransitionAnalysis(
            100,
            [
                new TransitionCandidate(TransitionTypes.Cut, 39, 40, 0.9, TransitionEffect.Split, new Dictionary<string, double> { ["step"] = 0.4 }),
                new TransitionCandidate(TransitionTypes.Dissolve, 69, 81, 0.8, TransitionEffect.Split, new Dictionary<string, double> { ["coherence"] = 0.95 }),
            ],
            [new TransitionShotFrames(0, 39), new TransitionShotFrames(40, 69), new TransitionShotFrames(81, 99)]),
        25, 1, 0, []));

    private const string GoldenItems =
        "[{\"entry\":\"shot\",\"index\":0,\"startFrame\":0,\"endFrame\":39,\"startSec\":0,\"endSec\":1.6},"
        + "{\"entry\":\"boundary\",\"index\":0,\"type\":\"cut\",\"firstFrame\":39,\"lastFrame\":40,\"startSec\":1.56,\"endSec\":1.6,\"durationSec\":0.04,\"confidence\":0.9,\"splitsShot\":true,\"evidence\":{\"step\":0.4},\"note\":null},"
        + "{\"entry\":\"shot\",\"index\":1,\"startFrame\":40,\"endFrame\":69,\"startSec\":1.6,\"endSec\":2.8}]";

    private FileRecord Seed(string kind = FileKinds.Video)
    {
        FileRecord file = new(Guid.NewGuid(), _projectId, "a.mp4", 10, 1, new string('b', 64), kind, "{}", FileStates.Indexed, DateTimeOffset.UnixEpoch);
        _store.InsertFile(file);
        return file;
    }

    private AnalysisReader Reader() => new(_store, _ => "v1") { ScreeningEnabled = true };

    [Fact]
    public void The_stored_result_pages_as_the_golden_items_the_hosted_reader_also_returns()
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "transitions", TransitionsFormat.Version, Stored(), null, DateTimeOffset.UnixEpoch));

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "transitions", 1.5, 2.0, Limit: 5));

        answer.Status.Should().Be(AnalysisStatus.Ready);
        JsonSerializer.Serialize(answer.Items).Should().Be(GoldenItems);
        ("[" + string.Join(",", TransitionsItems.Shape(Stored(), 1.5, 2.0).Items.Select(i => i.GetRawText())) + "]").Should().Be(GoldenItems);
    }

    [Fact]
    public void A_file_with_no_stored_result_answers_not_analysed_with_the_named_code()
    {
        FileRecord file = Seed();

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "transitions"));

        answer.Status.Should().Be(AnalysisStatus.NotAnalysed);
        answer.Code.Should().Be(TransitionsFormat.NotProducedLocally);
    }

    [Fact]
    public void A_media_reference_of_another_project_is_not_found()
    {
        FileRecord file = Seed();

        AnalysisAnswer answer = Reader().Read(Guid.NewGuid(), new AnalysisRequest(MediaRef.Of(file.Id), "transitions"));

        answer.Status.Should().Be(AnalysisStatus.NotFound);
    }

    [Fact]
    public void A_stored_result_that_cannot_be_read_is_degraded_with_the_named_code_never_empty_success()
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "transitions", TransitionsFormat.Version, "{not json", null, DateTimeOffset.UnixEpoch));

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "transitions"));

        answer.Status.Should().Be(AnalysisStatus.Degraded);
        answer.Code.Should().Be(TransitionsFormat.ResultUnreadable);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"boundaries\":null,\"shots\":[]}")]
    [InlineData("{\"boundaries\":[],\"shots\":null}")]
    public void A_stored_result_missing_its_lists_is_a_json_failure_not_a_crash(string json)
    {
        Exception? thrown = Record.Exception(() => TransitionsItems.Shape(json, 0, 100));

        thrown.Should().BeOfType<JsonException>();
    }

    [Fact]
    public void A_stored_result_missing_its_lists_is_degraded_with_the_named_code_not_a_crash()
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "transitions", TransitionsFormat.Version, "{\"boundaries\":null,\"shots\":[]}", null, DateTimeOffset.UnixEpoch));

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "transitions"));

        answer.Status.Should().Be(AnalysisStatus.Degraded);
        answer.Code.Should().Be(TransitionsFormat.ResultUnreadable);
    }

    [Fact]
    public void The_reader_is_found_by_the_seam_and_is_refused_while_the_switch_is_off()
    {
        LocalScreeningKindReaders.Find("transitions").Should().BeOfType<TransitionsLocalScreeningKindReader>();
        new AnalysisReader(_store, _ => "v1") { ScreeningEnabled = false }
            .Read(_projectId, new AnalysisRequest("file:" + Guid.NewGuid(), "transitions")).Code.Should().Be(ScreeningCodes.Disabled);
    }
}
