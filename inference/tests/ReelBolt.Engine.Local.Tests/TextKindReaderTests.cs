using AwesomeAssertions;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TextKindReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-text-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void The_local_engine_names_why_it_has_no_text_and_does_not_leak_other_projects_media()
    {
        var store = new LocalStore(_root);
        var project = store.UpsertProject("trip", Path.Combine(_root, "trip"));
        var file = new FileRecord(Guid.NewGuid(), project.Id, "a.mp4", 10, 1, new string('a', 64), FileKinds.Video, "{}", FileStates.Indexed, DateTimeOffset.UnixEpoch);
        store.InsertFile(file);
        var reader = new AnalysisReader(store, _ => "v1") { ScreeningEnabled = true };

        var answer = reader.Read(project.Id, new AnalysisRequest(MediaRef.Of(file.Id), "text"));
        var foreign = reader.Read(Guid.NewGuid(), new AnalysisRequest(MediaRef.Of(file.Id), "text"));

        answer.Status.Should().Be(AnalysisStatus.Refused);
        answer.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        LocalScreeningKindReaders.Find("text").Should().BeNull();
        reader.ScreeningStartRefusalFor("text")!.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        answer.Items.Should().BeNull();
        foreign.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        new AnalysisReader(store, _ => "v1") { ScreeningEnabled = false }.Read(project.Id, new AnalysisRequest(MediaRef.Of(file.Id), "text")).Code
            .Should().Be(ScreeningCodes.Disabled);
    }
}
