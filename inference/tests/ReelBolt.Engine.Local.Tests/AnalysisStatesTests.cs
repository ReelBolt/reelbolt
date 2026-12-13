using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AnalysisStatesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-states-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;

    public AnalysisStatesTests()
    {
        _store = new LocalStore(_root);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(FileStates.New, true, MediaAnalysisStates.Queued)]
    [InlineData(FileStates.Changed, true, MediaAnalysisStates.Queued)]
    [InlineData(FileStates.Indexed, true, MediaAnalysisStates.None)]
    [InlineData(FileStates.New, false, MediaAnalysisStates.None)]
    public void A_missing_row_is_queued_only_while_an_indexer_exists_and_has_not_reached_the_file(string fileState, bool indexerRuns, string expected)
    {
        var reader = new AnalysisReader(_store, _ => "v1") { IndexerRuns = indexerRuns };

        var states = reader.States(Video(fileState));

        states[FootageKinds.Shots].State.Should().Be(expected);
        states[FootageKinds.Silence].State.Should().Be(expected);
        states[FootageKinds.Beats].State.Should().Be(MediaAnalysisStates.NotApplicable);
        states[MediaAnalysisStates.TranscriptKind].State.Should().Be(MediaAnalysisStates.NotApplicable);
    }

    [Fact]
    public void A_row_wins_over_the_file_state_and_only_the_current_version_counts()
    {
        var file = Video(FileStates.New);
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, FootageKinds.Shots, "v1", "{}", null, DateTimeOffset.UnixEpoch));
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, FootageKinds.Motion, "old", "{}", null, DateTimeOffset.UnixEpoch));
        var reader = new AnalysisReader(_store, _ => "v1") { IndexerRuns = true };

        var states = reader.States(file);

        states[FootageKinds.Shots].State.Should().Be(MediaAnalysisStates.Ready);
        states[FootageKinds.Shots].UpdatedAt.Should().Be(DateTimeOffset.UnixEpoch);
        states[FootageKinds.Motion].State.Should().Be(MediaAnalysisStates.Queued);
    }

    [Fact]
    public void An_unreadable_probe_plans_no_kinds_so_nothing_is_queued_forever()
    {
        var file = Video(FileStates.New) with { ProbeJson = "not json" };
        var reader = new AnalysisReader(_store, _ => "v1") { IndexerRuns = true };

        var states = reader.States(file);

        states.Values.Should().OnlyContain(s => s.State == MediaAnalysisStates.NotApplicable);
    }

    [Fact]
    public void A_derivative_request_is_recorded_once_per_file_and_kind_and_cascades_with_the_file()
    {
        var project = _store.UpsertProject("trip", Path.Combine(_root, "trip"));
        var file = Video(FileStates.Indexed) with { ProjectId = project.Id };
        _store.InsertFile(file);
        var requests = new DerivativeRequestStore(_store);

        var first = requests.Record(project.Id, file.Id, ["proxy", "waveform"], "timeline-open", DateTimeOffset.UnixEpoch);
        var again = requests.Record(project.Id, file.Id, ["proxy", "waveform", "thumbnail"], "preview-retry", DateTimeOffset.UnixEpoch);

        first.Should().Be(2);
        again.Should().Be(1);
        Count().Should().Be(3);
        _store.DeleteFile(file.Id);
        Count().Should().Be(0);
    }

    private int Count()
    {
        using var connection = _store.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM derivative_requests";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static FileRecord Video(string state) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "a.mp4", 10, 1, new string('a', 64), FileKinds.Video, "{\"hasAudio\":true}", state, DateTimeOffset.UnixEpoch);
}
