using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class RenderRefusalTests : IDisposable
{
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-render-refusal-" + Guid.NewGuid().ToString("N"));
    private readonly LocalStore _store;
    private readonly TimelineStore _timelines;
    private readonly ProjectRecord _project;
    private readonly Guid _timelineId;

    public RenderRefusalTests()
    {
        var folder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(folder);
        _store = new LocalStore(_root);
        _project = _store.UpsertProject("trip", folder);
        _timelines = new TimelineStore(_store);
        _timelineId = Guid.NewGuid();

        var clip = new InsertClip(
            Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee02"),
            "insert",
            0,
            30,
            AssetRef: new AssetRef(AssetRefKind.ProjectFile, Guid.NewGuid(), null),
            InsertIntent: new InsertIntent(
                "media", "r0", new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: Guid.NewGuid())));
        var document = new EditTimeline(
            _timelineId,
            _project.Id,
            "doc",
            Settings,
            [new Track(Guid.Parse("44444444-4444-4444-8444-444444444444"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip])],
            []);
        _timelines.Insert(new TimelineRecord(
            _timelineId, _project.Id, document.Name,
            JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Insert_intents_are_refused_before_any_asset_or_mask_work()
    {
        var config = new TimelineRenderStepConfig(_timelineId, Preset: TimelineRenderPreset.Master, OutputFileName: "film.mp4");
        var render = new LocalTimelineRender(_store, _timelines, new LocalRenderOptions());

        var act = () => render.RenderAsync(_project.Id, _timelineId, config, null, default);

        var error = await act.Should().ThrowAsync<LocalRenderException>();
        error.Which.Code.Should().Be(LocalRenderCodes.InsertIntentsUnsupported);
        Directory.Exists(Path.Combine(_project.Path, "renders")).Should().BeFalse();
        _store.ListFiles(_project.Id).Should().BeEmpty();
    }
}
