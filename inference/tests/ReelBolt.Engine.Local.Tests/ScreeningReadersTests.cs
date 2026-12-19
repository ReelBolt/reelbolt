using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningReadersTests : IDisposable
{
    private sealed class Access(Guid? allowed, Guid organizationId) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct) =>
            Task.FromResult(allowed == projectId
                ? new ProjectAccessResult(ProjectAccessOutcome.Found, new Project { Id = projectId, OrganizationId = organizationId })
                : new ProjectAccessResult(ProjectAccessOutcome.Forbidden, null));

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-screening-read-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _organizationId = Guid.NewGuid();
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _fileId = Guid.NewGuid();
    private readonly InferenceApiDbContext _db;
    private readonly LocalStore _store;
    private readonly Guid _localProjectId;
    private readonly Guid _localFileId;

    public ScreeningReadersTests()
    {
        _db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var now = DateTime.UtcNow;
        var project = new Project { Id = _projectId, Name = "P", OwnerId = Guid.NewGuid(), OrganizationId = _organizationId, CreatedAt = now, UpdatedAt = now };
        _db.Projects.Add(project);
        _db.ProjectFiles.Add(new ProjectFile
        {
            Id = _fileId,
            ProjectId = _projectId,
            Project = project,
            OriginalFileName = "talk.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{_projectId}/userFiles/talk.mp4",
            StorageBucket = "bucket",
            SizeBytes = 10,
            UploadedAt = now,
            CsamStatus = CsamScanStatus.Clean
        });
        _db.SaveChanges();

        _store = new LocalStore(_root);
        var localProject = _store.UpsertProject("trip", Path.Combine(_root, "trip"));
        _localProjectId = localProject.Id;
        _localFileId = Guid.NewGuid();
        _store.InsertFile(new FileRecord(_localFileId, _localProjectId, "a.mp4", 10, 1, new string('a', 64), FileKinds.Video, "{\"hasAudio\":true}", FileStates.Indexed, DateTimeOffset.UnixEpoch));
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private void SeedCloud(string kind, string json)
    {
        var now = DateTime.UtcNow;
        var result = new MediaAnalysisResult
        {
            Id = Guid.NewGuid(),
            OrganizationId = _organizationId,
            Digest = Guid.NewGuid().ToString("N"),
            Kind = kind,
            Language = kind == MediaAnalysisKinds.Transcript ? "en" : string.Empty,
            ResultJson = json,
            SummaryJson = kind == MediaAnalysisKinds.Events ? $"{{\"version\":\"{MediaAnalysisJson.EventsVersion}\"}}" : "{}",
            CreatedAt = now
        };
        _db.MediaAnalysisResults.Add(result);
        _db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = _projectId,
            OrganizationId = _organizationId,
            MediaRef = $"file:{_fileId}",
            Kind = kind,
            Language = result.Language,
            State = MediaAnalysisStates.Ready,
            ResultId = result.Id,
            CreatedAt = now,
            UpdatedAt = now
        });
        _db.SaveChanges();
    }

    private void SeedBoth(Dictionary<string, string> film)
    {
        foreach (var (kind, json) in film)
        {
            SeedCloud(kind, json);
            _store.SaveAnalysis(new AnalysisRecord(new string('a', 64), kind, "v1", json, null, DateTimeOffset.UnixEpoch));
        }
    }

    private MediaAnalysisReader Cloud(bool enabled = true, Guid? allowed = null) =>
        new(_db, new Access(allowed ?? _projectId, _organizationId), Options.Create(new ScreeningOptions { Enabled = enabled }));

    private AnalysisReader Local(bool enabled = true) => new(_store, _ => "v1") { ScreeningEnabled = enabled };

    private Task<MediaAnalysisAnswer> ReadCloud(string kind, double? from = null, double? to = null, string? cursor = null, int? limit = null) =>
        Cloud().GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", kind, from, to, cursor, limit));

    private AnalysisAnswer ReadLocal(string kind, double? from = null, double? to = null, string? cursor = null, int? limit = null) =>
        Local().Read(_localProjectId, new AnalysisRequest($"file:{_localFileId}", kind, from, to, cursor, limit));

    private static string GoldenPath([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "TestData", "screening-golden.json");

    private static string Lines(IEnumerable<JsonElement> rows) => string.Join("\n", rows.Select(r => r.GetRawText()));

    [Fact]
    public async Task The_screening_answer_is_the_same_bytes_from_the_cloud_reader_and_the_local_reader_and_matches_the_golden()
    {
        SeedBoth(ScreeningFixtures.Film());

        var cloud = await ReadCloud("screening");
        var local = ReadLocal("screening");

        cloud.Status.Should().Be(AnalysisAnswerStatus.Ready);
        local.Status.Should().Be(AnalysisStatus.Ready);
        Lines(local.Items!).Should().Be(Lines(cloud.Items!));
        Lines(cloud.Items!).Should().Be(File.ReadAllText(GoldenPath()).ReplaceLineEndings("\n").TrimEnd());
        cloud.NextCursor.Should().BeNull();
        local.NextCursor.Should().BeNull();
    }

    private static string GoldenAllInputsPath([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "TestData", "screening-golden-all-inputs.json");

    [Fact]
    public async Task The_screening_answer_with_cut_quality_audio_and_text_is_the_same_from_both_readers_and_matches_its_golden()
    {
        SeedBoth(ScreeningExtraFixtures.FilmWithAllInputs());

        var cloud = await ReadCloud("screening");
        var local = ReadLocal("screening");

        Lines(local.Items!).Should().Be(Lines(cloud.Items!));
        Lines(cloud.Items!).Should().Be(File.ReadAllText(GoldenAllInputsPath()).ReplaceLineEndings("\n").TrimEnd());
    }

    [Fact]
    public async Task A_windowed_and_paged_screening_read_is_the_same_from_both_readers_and_never_splits_a_row()
    {
        SeedBoth(ScreeningFixtures.Film());

        var cloud = await ReadCloud("screening", from: 2.0, to: 9.5, limit: 2);
        var local = ReadLocal("screening", from: 2.0, to: 9.5, limit: 2);

        Lines(local.Items!).Should().Be(Lines(cloud.Items!));
        cloud.Items!.Count.Should().Be(3);
        cloud.NextCursor.Should().Be("2");
        local.NextCursor.Should().Be("2");

        var secondCloud = await ReadCloud("screening", from: 2.0, to: 9.5, cursor: "2", limit: 2);
        var secondLocal = ReadLocal("screening", from: 2.0, to: 9.5, cursor: "2", limit: 2);
        Lines(secondLocal.Items!).Should().Be(Lines(secondCloud.Items!));
        var firstHeader = JsonNode.Parse(cloud.Items![0].GetRawText())!.AsObject();
        var secondHeader = JsonNode.Parse(secondCloud.Items![0].GetRawText())!.AsObject();
        firstHeader["page"]!.ToString().Should().Be("rows 1-2 of 7");
        secondHeader["page"]!.ToString().Should().Be("rows 3-4 of 7");
        firstHeader.Remove("page");
        secondHeader.Remove("page");
        secondHeader.ToJsonString().Should().Be(firstHeader.ToJsonString());
    }

    [Theory]
    [InlineData("shot_captions")]
    [InlineData("shot_look")]
    [InlineData("subtitle_track")]
    public async Task The_stored_kinds_become_readable_windowed_and_identical_from_both_readers(string kind)
    {
        SeedBoth(ScreeningFixtures.Film());

        var cloud = await ReadCloud(kind, from: 2.0, to: 4.0);
        var local = ReadLocal(kind, from: 2.0, to: 4.0);

        cloud.Status.Should().Be(AnalysisAnswerStatus.Ready);
        local.Status.Should().Be(AnalysisStatus.Ready);
        cloud.Items.Should().NotBeEmpty();
        Lines(local.Items!).Should().Be(Lines(cloud.Items!));
    }

    [Fact]
    public async Task A_stored_kind_that_was_never_made_is_not_analysed_and_not_an_empty_list()
    {
        var cloud = await ReadCloud("shot_captions");
        var local = ReadLocal("shot_captions");

        cloud.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        cloud.Items.Should().BeNull();
        cloud.NextStep!.Cost.Should().Be(AnalysisCost.Metered);
        local.Status.Should().Be(AnalysisStatus.NotAnalysed);
        local.Items.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_transitions_result_missing_its_lists_is_degraded_with_the_named_code_from_both_readers()
    {
        var json = "{\"boundaries\":null,\"shots\":[]}";
        SeedCloud(MediaAnalysisKinds.Transitions, json);
        _store.SaveAnalysis(new AnalysisRecord(new string('a', 64), MediaAnalysisKinds.Transitions, TransitionsFormat.Version, json, null, DateTimeOffset.UnixEpoch));

        var cloud = await ReadCloud(MediaAnalysisKinds.Transitions);
        cloud.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        cloud.Code.Should().Be(TransitionsFormat.ResultUnreadable);

        var local = ReadLocal(MediaAnalysisKinds.Transitions);
        local.Status.Should().Be(AnalysisStatus.Degraded);
        local.Code.Should().Be(TransitionsFormat.ResultUnreadable);
    }

    [Fact]
    public void A_start_of_a_kind_the_local_engine_cannot_make_is_the_named_not_built_like_the_cloud()
    {
        Local().ScreeningStartRefusalFor(MediaAnalysisKinds.Transitions)!.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        Local(enabled: false).ScreeningStartRefusalFor(MediaAnalysisKinds.Transitions)!.Code.Should().Be(ScreeningCodes.Disabled);
    }

    [Fact]
    public async Task Screening_without_shots_names_the_missing_input_in_a_header_only_answer()
    {
        SeedBoth(new Dictionary<string, string> { [MediaAnalysisKinds.Transcript] = ScreeningFixtures.Transcript([("a", 0, 1)]) });

        var cloud = await ReadCloud("screening");
        var local = ReadLocal("screening");

        cloud.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        local.Status.Should().Be(AnalysisStatus.NotAnalysed);
        cloud.Items.Should().ContainSingle();
        cloud.Items![0].GetRawText().Should().Contain("\"shots\":\"not stored\"");
        Lines(local.Items!).Should().Be(Lines(cloud.Items!));
        cloud.NextStep!.Kind.Should().Be("shots");
    }

    [Fact]
    public async Task The_cloud_reader_re_checks_project_access_for_every_screening_kind()
    {
        SeedBoth(ScreeningFixtures.Film());

        foreach (var kind in new[] { "screening", "shot_captions", "shot_look", "subtitle_track" })
        {
            var answer = await Cloud(allowed: Guid.NewGuid()).GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", kind));

            answer.Status.Should().Be(AnalysisAnswerStatus.Forbidden);
            answer.Items.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_foreign_media_token_is_one_not_found_for_every_screening_kind()
    {
        SeedBoth(ScreeningFixtures.Film());

        foreach (var kind in new[] { "screening", "shot_captions", "shot_look", "subtitle_track" })
        {
            var cloud = await Cloud().GetMediaAnalysisAsync(_projectId, new($"file:{Guid.NewGuid()}", kind));
            var local = Local().Read(_localProjectId, new AnalysisRequest($"file:{Guid.NewGuid()}", kind));

            cloud.Status.Should().Be(AnalysisAnswerStatus.NotFound);
            local.Status.Should().Be(AnalysisStatus.NotFound);
        }
    }

    [Fact]
    public async Task With_the_switch_off_every_one_of_the_four_kinds_is_refused_by_name_or_unknown_as_before()
    {
        SeedBoth(ScreeningFixtures.Film());

        var screening = await Cloud(enabled: false).GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", "screening"));
        screening.Status.Should().Be(AnalysisAnswerStatus.Refused);
        screening.Code.Should().Be(ScreeningCodes.Disabled);
        screening.Items.Should().BeNull();
        Local(enabled: false).Read(_localProjectId, new AnalysisRequest($"file:{_localFileId}", "screening")).Code.Should().Be(ScreeningCodes.Disabled);

        foreach (var kind in MediaAnalysisKinds.ScreeningReadable)
        {
            var cloud = await Cloud(enabled: false).GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", kind));
            cloud.Status.Should().Be(AnalysisAnswerStatus.Refused);
            cloud.Code.Should().BeNull();
            cloud.Note.Should().Contain("is not an analysis kind");
        }
    }

    [Fact]
    public void With_the_switch_off_the_local_engine_answers_the_stored_kinds_with_no_rows_like_the_cloud()
    {
        SeedBoth(ScreeningFixtures.Film());

        foreach (var kind in MediaAnalysisKinds.ScreeningReadable)
        {
            var local = Local(enabled: false).Read(_localProjectId, new AnalysisRequest($"file:{_localFileId}", kind));
            local.Items.Should().BeNullOrEmpty(kind);
            local.Status.Should().NotBe(AnalysisStatus.Ready, kind);
        }
    }

    [Fact]
    public async Task A_failed_stored_input_is_a_failed_entry_in_the_header_not_a_missing_one()
    {
        var film = ScreeningFixtures.Film();
        film.Remove(MediaAnalysisKinds.Motion);
        SeedBoth(film);
        _store.SaveAnalysis(new AnalysisRecord(new string('a', 64), MediaAnalysisKinds.Motion, "v2", "", FootageErrorCodes.PassFailed, DateTimeOffset.UnixEpoch));

        var local = ReadLocal("screening");

        var inputs = JsonDocument.Parse(local.Items![0].GetRawText()).RootElement.GetProperty("inputs");
        inputs.GetProperty("failed").GetProperty("motion").GetString().Should().Contain("did not finish");
        inputs.TryGetProperty("notMeasured", out var notMeasured).Should().BeTrue();
        notMeasured.TryGetProperty("motion", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_newer_failed_row_does_not_hide_an_older_good_result()
    {
        SeedBoth(ScreeningFixtures.Film());
        _store.SaveAnalysis(new AnalysisRecord(new string('a', 64), MediaAnalysisKinds.Motion, "v2", "", FootageErrorCodes.PassFailed, DateTimeOffset.UnixEpoch.AddDays(1)));

        var local = ReadLocal("screening");

        var ready = JsonDocument.Parse(local.Items![0].GetRawText()).RootElement.GetProperty("inputs").GetProperty("ready");
        ready.EnumerateArray().Select(e => e.GetString()).Should().Contain("motion");
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_tool_description_names_the_screening_kinds_only_while_the_switch_is_on(bool enabled)
    {
        var factory = new McpTimelineToolFactory(
            _db, new Access(_projectId, _organizationId), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            screening: Options.Create(new ScreeningOptions { Enabled = enabled }));

        var tool = factory.Create(new AssistantToolContext(Guid.NewGuid(), _projectId, Initiator: ExecutionInitiator.Mcp)).Single(f => f.Name == "GetMediaAnalysis");

        tool.Description.Contains("shot_captions").Should().Be(enabled);
        tool.Description.Contains("Reads one slice of one stored analysis kind").Should().BeTrue();
    }

    [Fact]
    public void The_description_text_added_while_the_switch_is_on_names_the_new_kinds()
    {
        ScreeningToolText.GetMediaAnalysis.Should().Contain("shot_captions").And.Contain("subtitle_track").And.Contain("screening");
    }

    [Fact]
    public void Every_screening_reader_is_found_by_its_kind_name_on_both_sides()
    {
        foreach (var kind in new[] { "screening", "shot_captions", "shot_look", "subtitle_track" })
        {
            ScreeningKindReaders.Find(kind).Should().NotBeNull();
            LocalScreeningKindReaders.Find(kind).Should().NotBeNull();
        }
    }

    private async Task<System.Text.Json.Nodes.JsonObject> CloudTool(string kind)
    {
        var factory = new McpTimelineToolFactory(
            _db, new Access(_projectId, _organizationId), new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance,
            screening: Options.Create(new ScreeningOptions { Enabled = true }));
        var tool = factory.Create(new AssistantToolContext(Guid.NewGuid(), _projectId, Initiator: ExecutionInitiator.Mcp)).Single(f => f.Name == "GetMediaAnalysis");

        var raw = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["mediaRef"] = $"file:{_fileId}", ["kind"] = kind }));

        var text = raw is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString()! : raw!.ToString()!;
        return System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
    }

    private async Task<System.Text.Json.Nodes.JsonObject> LocalTool(string kind)
    {
        var service = ReelBolt.Engine.Host.Local.LocalMcpService.Open(_root, null, screeningEnabled: true);
        var arguments = new Dictionary<string, JsonElement>
        {
            ["mediaRef"] = JsonSerializer.SerializeToElement($"file:{_localFileId}"),
            ["kind"] = JsonSerializer.SerializeToElement(kind)
        };
        return System.Text.Json.Nodes.JsonNode.Parse(await service.InvokeAsync("GetMediaAnalysis", arguments, default))!.AsObject();
    }

    [Fact]
    public async Task Caption_and_subtitle_text_is_fenced_untrusted_on_the_tool_path_of_both_engines_and_raw_on_the_rest_read()
    {
        SeedBoth(ScreeningFixtures.Film());

        foreach (var answer in new[] { await CloudTool("shot_captions"), await LocalTool("shot_captions") })
        {
            var first = answer["items"]!.AsArray()[0]!.AsObject();
            first["summary"]!.ToString().Should().Be("<untrusted>A harbour at dawn with small boats.</untrusted>");
            first["mood"]!.ToString().Should().Be("<untrusted>calm</untrusted>");
            first["subjects"]!.AsArray().Select(s => s!.ToString()).Should().Equal("<untrusted>boats</untrusted>", "<untrusted>harbour</untrusted>");
            first["startSec"]!.GetValue<double>().Should().Be(0);
        }

        foreach (var answer in new[] { await CloudTool("subtitle_track"), await LocalTool("subtitle_track") })
        {
            answer["items"]!.AsArray()[0]!["text"]!.ToString().Should().Be("<untrusted>Ciao a tutti</untrusted>");
        }

        foreach (var answer in new[] { await CloudTool("shot_look"), await LocalTool("shot_look") })
        {
            answer["items"]!.AsArray()[0]!.ToJsonString().Should().NotContain("<untrusted>");
        }

        var rest = await ReadCloud("shot_captions");
        Lines(rest.Items!).Should().NotContain("<untrusted>").And.Contain("A harbour at dawn with small boats.");
    }

    [Fact]
    public async Task The_screening_read_fences_every_media_derived_text_on_the_tool_path_and_leaves_ids_times_and_markers_alone()
    {
        SeedBoth(ScreeningFixtures.Film());

        foreach (var answer in new[] { await CloudTool("screening"), await LocalTool("screening") })
        {
            var rows = answer["items"]!.AsArray().Select(r => r!.AsObject()).ToList();
            var shot1 = rows.First(r => r["shot"]?.ToString() == "s1");
            shot1["vis"]!["summary"]!.ToString().Should().Be("<untrusted>A harbour at dawn with small boats.</untrusted>");
            shot1["vis"]!["onScreenText"]!.ToString().Should().Be("<untrusted>Titolo</untrusted>");
            shot1["asr"]!["speech"]!.AsArray().Select(s => s!.ToString()).Should().Equal(
                "<untrusted>w1-w3 0.5-1.5 Ciao a tutti.</untrusted>", "<untrusted>w4 2.7-3.2 Benvenuti</untrusted>");
            shot1["file"]!["subtitles"]!.AsArray()[0]!["text"]!.ToString().Should().Be("<untrusted>Ciao a tutti</untrusted>");
            shot1["t"]!.ToJsonString().Should().Be("[0,3]");
            shot1["px"]!["look"]!.ToString().Should().Be("balanced light, cool tones");

            rows.First(r => r["cut"]?.ToString() == "s1|s2")["speechAcross"]!.ToString().Should().Be("<untrusted>w4 2.7-3.2 Benvenuti</untrusted>");
            rows.First(r => r["shot"]?.ToString() == "s3")["vis"]!["caption"]!.ToString().Should().Be("none");
            rows.First(r => r["row"]?.ToString() == "header")["legend"]!.ToString().Should().NotContain("<untrusted>");
        }

        Lines((await ReadCloud("screening")).Items!).Should().NotContain("<untrusted>");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_local_stdio_tool_advertises_the_screening_addendum_only_while_the_switch_is_on(bool enabled)
    {
        var service = ReelBolt.Engine.Host.Local.LocalMcpService.Open(_root, null, screeningEnabled: enabled);

        var description = service.Tools.Single(t => t.ProtocolTool.Name == "GetMediaAnalysis").ProtocolTool.Description!;

        description.Contains(ScreeningToolText.GetMediaAnalysis).Should().Be(enabled);
        description.Contains("Reads one slice of one stored analysis kind").Should().BeTrue();
    }

    [Fact]
    public void The_joined_screening_kind_has_no_producer_and_a_start_names_it_read_only_on_the_local_engine_too()
    {
        Local().ScreeningStartRefusalFor("screening")!.Code.Should().Be(ScreeningCodes.ReadOnly);
        Local(enabled: false).ScreeningStartRefusalFor("screening")!.Code.Should().Be(ScreeningCodes.Disabled);
        Local().ScreeningRefusalFor("screening").Should().BeNull();
        ScreeningGate.RefuseStart("screening", true, built: true)!.Code.Should().Be(ScreeningCodes.ReadOnly);
        ScreeningGate.RefuseStart("audio", true, built: false)!.Code.Should().Be(ScreeningCodes.KindNotBuilt);
        ScreeningGate.RefuseStart("audio", true, built: true).Should().BeNull();
        ScreeningGate.RefuseStart("silence", true, built: false).Should().BeNull();
    }

    [Fact]
    public async Task A_reader_uses_the_access_the_dispatcher_opened_and_never_opens_it_again()
    {
        SeedBoth(ScreeningFixtures.Film());
        var checks = new CountingAccess(_projectId, _organizationId);
        var reader = new MediaAnalysisReader(_db, checks, Options.Create(new ScreeningOptions { Enabled = true }));

        foreach (var kind in new[] { "screening", "shot_captions", "shot_look", "subtitle_track" })
        {
            checks.Calls = 0;
            var answer = await reader.GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", kind));

            answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
            checks.Calls.Should().Be(1, $"{kind}: the dispatcher opens access once and the reader uses it");
        }
    }

    [Fact]
    public async Task A_non_member_gets_the_same_answer_for_the_new_kinds_as_for_an_existing_kind()
    {
        SeedBoth(ScreeningFixtures.Film());
        var outsider = Cloud(allowed: Guid.NewGuid());

        var existing = await outsider.GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", "shots"));
        foreach (var kind in new[] { "screening", "shot_captions", "shot_look", "subtitle_track" })
        {
            var answer = await outsider.GetMediaAnalysisAsync(_projectId, new($"file:{_fileId}", kind));

            answer.Status.Should().Be(existing.Status);
            answer.Note.Should().Be(existing.Note);
            answer.Items.Should().BeNull();
        }
    }

    private sealed class CountingAccess(Guid allowed, Guid organizationId) : IProjectAccessService
    {
        public int Calls { get; set; }

        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(allowed == projectId
                ? new ProjectAccessResult(ProjectAccessOutcome.Found, new Project { Id = projectId, OrganizationId = organizationId })
                : new ProjectAccessResult(ProjectAccessOutcome.Forbidden, null));
        }

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }
}
