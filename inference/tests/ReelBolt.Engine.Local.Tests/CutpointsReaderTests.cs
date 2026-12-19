using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class CutpointsReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-cutpoints-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly Guid _projectId;

    public CutpointsReaderTests()
    {
        _store = new LocalStore(_root);
        _projectId = _store.UpsertProject("trip", Path.Combine(_root, "trip")).Id;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    public static string Stored() => JsonSerializer.Serialize(
        new CutPointResult(
            CutPointFormat.Version,
            "0123456789abcdef",
            10,
            25,
            [new CutPointInputState("acoustics", "ready"), new CutPointInputState("transcript", "notMeasured", "speech was not measured")],
            [
                new CutPointCandidate("c1", 2.5, 62, 0.912, "clean", "both", new CutPointReasons(WidthMs: 420, DipDb: 21.5, SentenceEnd: true), ["word:0123456789abcdef:w3"]),
                new CutPointCandidate("c2", 6, 150, 0.31, "usable", "picture", new CutPointReasons(ShotBoundary: true, TransitionType: "cut"), []),
                new CutPointCandidate("c3", 8, 200, 0.2, "risky", "audio", new CutPointReasons(BeatOffsetMs: 40), []),
            ],
            [new CutPointNoCut(1, 2.2, "word", "audio", 0.9, 3), new CutPointNoCut(5, 5.8, "transition:dissolve", "picture", 0.8)],
            new CutPointCounts(1, 1, 1, 2, 1.9, 0.19, 0),
            ["transcript notMeasured: speech was not measured"]),
        CutPointFormat.Json);

    public const string GoldenWindow =
        "[{\"entry\":\"inputs\",\"mediaKey\":\"0123456789abcdef\",\"durationSec\":10,\"fps\":25,\"inputs\":[{\"name\":\"acoustics\",\"state\":\"ready\"},{\"name\":\"transcript\",\"state\":\"notMeasured\",\"note\":\"speech was not measured\"}],\"counts\":{\"clean\":1,\"usable\":1,\"risky\":1,\"noCutRanges\":2,\"noCutSec\":1.9,\"noCutShare\":0.19,\"suppressedInsideNoCut\":0},\"notes\":[\"transcript notMeasured: speech was not measured\"]},"
        + "{\"entry\":\"noCut\",\"startSec\":5,\"endSec\":5.8,\"reason\":\"transition:dissolve\",\"scope\":\"picture\",\"sure\":0.8},"
        + "{\"entry\":\"cut\",\"id\":\"c2\",\"timeSec\":6,\"frame\":150,\"score\":0.31,\"grade\":\"usable\",\"sides\":\"picture\",\"reasons\":{\"shotBoundary\":true,\"transitionType\":\"cut\"},\"anchors\":[]}]";

    private FileRecord Seed()
    {
        FileRecord file = new(Guid.NewGuid(), _projectId, "a.mp4", 10, 1, new string('b', 64), FileKinds.Video, "{}", FileStates.Indexed, DateTimeOffset.UnixEpoch);
        _store.InsertFile(file);
        return file;
    }

    private AnalysisReader Reader() => new(_store, _ => "v1") { ScreeningEnabled = true };

    [Fact]
    public void The_stored_result_pages_as_the_golden_items_the_hosted_reader_also_returns()
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "cutpoints", CutPointFormat.Version, Stored(), null, DateTimeOffset.UnixEpoch));

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "cutpoints", 5.0, 7.0, Limit: 5));

        answer.Status.Should().Be(AnalysisStatus.Ready);
        JsonSerializer.Serialize(answer.Items).Should().Be(GoldenWindow);
        ("[" + string.Join(",", CutPointItems.Shape(Stored(), 5.0, 7.0).Items.Select(i => i.GetRawText())) + "]").Should().Be(GoldenWindow);
    }

    [Fact]
    public void A_minimum_grade_hides_the_lower_grades_and_the_inputs_stay_first()
    {
        CutPointItems.Shaped usable = CutPointItems.Shape(Stored(), 0, 10, CutPointFormat.Usable);
        CutPointItems.Shaped clean = CutPointItems.Shape(Stored(), 0, 10, CutPointFormat.Clean);

        usable.Items.Select(i => i.GetProperty("entry").GetString()).Should().Equal("inputs", "noCut", "cut", "noCut", "cut");
        CutPointItems.Shaped everything = CutPointItems.Shape(Stored(), 0, 10, CutPointFormat.Risky);
        CutPointItems.Shaped byDefault = CutPointItems.Shape(Stored(), 0, 10);

        static IEnumerable<string?> Cuts(CutPointItems.Shaped s) => s.Items.Where(i => i.GetProperty("entry").GetString() == "cut").Select(i => i.GetProperty("id").GetString());
        Cuts(clean).Should().Equal("c1", "c2");
        Cuts(byDefault).Should().Equal("c1", "c2");
        Cuts(everything).Should().Equal("c1", "c2", "c3");
        byDefault.Items[0].GetProperty("hiddenRisky").GetInt32().Should().Be(1);
        byDefault.Items[0].TryGetProperty("hiddenUsable", out _).Should().BeFalse();
    }

    [Fact]
    public void A_file_with_no_stored_result_answers_not_analysed_with_the_named_code()
    {
        FileRecord file = Seed();

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "cutpoints"));

        answer.Status.Should().Be(AnalysisStatus.NotAnalysed);
        answer.Code.Should().Be(CutPointFormat.NotProducedLocally);
    }

    [Fact]
    public void A_media_reference_of_another_project_is_not_found()
    {
        FileRecord file = Seed();

        Reader().Read(Guid.NewGuid(), new AnalysisRequest(MediaRef.Of(file.Id), "cutpoints")).Status.Should().Be(AnalysisStatus.NotFound);
    }

    [Fact]
    public void A_stored_result_that_cannot_be_read_is_degraded_never_empty_success()
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "cutpoints", CutPointFormat.Version, "{not json", null, DateTimeOffset.UnixEpoch));

        Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "cutpoints")).Status.Should().Be(AnalysisStatus.Degraded);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"version\":\"cutpoints-1\",\"candidates\":null,\"noCut\":null}")]
    [InlineData("{\"version\":\"cutpoints-1\",\"candidates\":[null],\"noCut\":[null]}")]
    public void A_wrong_shape_stored_result_is_degraded_with_the_named_code_never_a_crash(string json)
    {
        FileRecord file = Seed();
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, "cutpoints", CutPointFormat.Version, json, null, DateTimeOffset.UnixEpoch));

        AnalysisAnswer answer = Reader().Read(_projectId, new AnalysisRequest(MediaRef.Of(file.Id), "cutpoints"));

        answer.Status.Should().Be(AnalysisStatus.Degraded);
        answer.Code.Should().Be("cutpoints_result_unreadable");
    }

    [Fact]
    public void The_reader_is_found_by_the_seam_and_is_refused_while_the_switch_is_off()
    {
        LocalScreeningKindReaders.Find("cutpoints").Should().BeOfType<CutpointsLocalScreeningKindReader>();
        new AnalysisReader(_store, _ => "v1") { ScreeningEnabled = false }
            .Read(_projectId, new AnalysisRequest("file:" + Guid.NewGuid(), "cutpoints")).Code.Should().Be(ScreeningCodes.Disabled);
    }
}
