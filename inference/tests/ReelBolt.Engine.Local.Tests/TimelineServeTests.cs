using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TimelineServeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-tl-" + Guid.NewGuid().ToString("N"));
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;
    private string _projectId = null!;
    private string _otherProjectId = null!;
    private Guid _fileId;
    private Guid _otherFileId;

    private string Timelines => $"/api/public/v1/projects/{_projectId}/timelines";

    private TimelineStore Store => new(new LocalStore(_root));

    public async Task InitializeAsync()
    {
        foreach (var name in new[] { "trip", "other" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
            await File.WriteAllTextAsync(Path.Combine(_root, name, "clip.mp4"), "0123456789");
        }

        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None);
        _client = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        (_projectId, _fileId) = await ProjectWithFileAsync("trip");
        (_otherProjectId, _otherFileId) = await ProjectWithFileAsync("other");
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Create_blank_timeline_answers_the_hosted_shape()
    {
        // When creating a timeline with only a name
        var response = await _client.PostAsJsonAsync(Timelines, new { name = "  Rough cut  " });

        // Then it is 201 with revision 1, the blank document and no edit permission field
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadAsync(response);
        body.GetProperty("name").GetString().Should().Be("Rough cut");
        body.GetProperty("revision").GetInt32().Should().Be(1);
        body.GetProperty("projectId").GetString().Should().Be(_projectId);
        body.GetProperty("unplacedItems").GetArrayLength().Should().Be(0);
        body.TryGetProperty("canEdit", out _).Should().BeFalse();
        var document = body.GetProperty("document");
        document.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        document.GetProperty("tracks").EnumerateArray().Select(t => t.GetProperty("kind").GetString()).Should().Equal("video", "audio");
        document.GetProperty("id").GetString().Should().Be(body.GetProperty("id").GetString());

        // And revision 1 is snapshotted
        Store.Snapshots(Guid.Parse(body.GetProperty("id").GetString()!)).Should().Equal([(1, "milestone", (string?)null)]);
    }

    [Fact]
    public async Task Create_applies_chosen_settings_and_refuses_unusable_ones()
    {
        // When creating with a vertical format and with an impossible one
        var chosen = await _client.PostAsJsonAsync(Timelines, new { name = "V", settings = BlankSettings(1080, 1920, 24) });
        var wrong = await _client.PostAsJsonAsync(Timelines, new { name = "V", settings = BlankSettings(4, 1920, 24) });

        // Then the first is kept and the second is a 400 with the hosted wording
        chosen.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadAsync(chosen)).GetProperty("document").GetProperty("settings").GetProperty("width").GetInt32().Should().Be(1080);
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(wrong, "invalid_request", "The chosen format is not supported: the picture size must be between 16 and 8192 pixels.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("line\nbreak")]
    public async Task Create_refuses_unusable_names(string name)
    {
        // When creating with a bad name
        var response = await _client.PostAsJsonAsync(Timelines, new { name });

        // Then it is a 400
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(response, "invalid_request");
    }

    [Fact]
    public async Task Create_refuses_a_name_longer_than_the_hosted_limit_and_a_missing_body()
    {
        // When creating with 201 characters and with no body at all
        var tooLong = await _client.PostAsJsonAsync(Timelines, new { name = new string('x', 201) });
        var empty = await _client.PostAsync(Timelines, new StringContent(string.Empty, Encoding.UTF8, "application/json"));

        // Then both are 400
        await AssertErrorAsync(tooLong, "invalid_request", "The name can be at most 200 characters long.");
        await AssertErrorAsync(empty, "invalid_request");
    }

    [Fact]
    public async Task Create_refuses_a_step_result_seed_and_an_unknown_project()
    {
        // When seeding from a step result and creating in a project that does not exist
        var seeded = await _client.PostAsJsonAsync(Timelines, new { name = "S", stepResultId = Guid.NewGuid() });
        var lost = await _client.PostAsJsonAsync($"/api/public/v1/projects/{Guid.NewGuid()}/timelines", new { name = "S" });

        // Then both are 404
        seeded.StatusCode.Should().Be(HttpStatusCode.NotFound);
        lost.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(lost, "not_found", "The project was not found.");
    }

    [Fact]
    public async Task Create_from_a_document_takes_new_ids_and_validates_it()
    {
        // Given a document that plays a file of the project, and one that plays a file of another project
        var source = await CreateAsync();
        var good = WithClip(source.Document, _fileId);
        var foreign = WithClip(source.Document, _otherFileId);

        // When creating from each
        var created = await _client.PostAsJsonAsync(Timelines, new { name = "Copy", document = good });
        var refused = await _client.PostAsJsonAsync(Timelines, new { name = "Copy", document = foreign });

        // Then the good one is a new timeline of this project and the foreign one is refused
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadAsync(created);
        body.GetProperty("id").GetString().Should().NotBe(source.Id.ToString());
        body.GetProperty("document").GetProperty("id").GetString().Should().Be(body.GetProperty("id").GetString());
        body.GetProperty("document").GetProperty("projectId").GetString().Should().Be(_projectId);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(refused, "invalid_document");
    }

    [Fact]
    public async Task Create_refuses_settings_and_document_together()
    {
        // When both are sent
        var source = await CreateAsync();
        var response = await _client.PostAsJsonAsync(Timelines, new { name = "Both", document = source.Document, settings = BlankSettings(1920, 1080, 30) });

        // Then it is a 400
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Get_answers_the_document_revision_and_edit_permission()
    {
        // Given a timeline
        var created = await CreateAsync();

        // When reading it
        var response = await _client.GetAsync($"{Timelines}/{created.Id}");

        // Then it carries the document, the revision, canEdit and no unplaced anchors
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("revision").GetInt32().Should().Be(1);
        body.GetProperty("canEdit").GetBoolean().Should().BeTrue();
        body.GetProperty("unplacedAnchors").GetArrayLength().Should().Be(0);
        body.GetProperty("document").GetProperty("name").GetString().Should().Be("Cut");
        body.TryGetProperty("unplacedItems", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Get_is_404_for_an_unknown_timeline_a_foreign_project_and_a_deleted_row()
    {
        // Given a timeline of the trip project
        var created = await CreateAsync();

        // When reading it through another project, an unknown id and after it is soft deleted
        var foreign = await _client.GetAsync($"/api/public/v1/projects/{_otherProjectId}/timelines/{created.Id}");
        var unknown = await _client.GetAsync($"{Timelines}/{Guid.NewGuid()}");
        using (var connection = new LocalStore(_root).Open())
        {
            using var delete = connection.CreateCommand();
            delete.CommandText = "UPDATE timelines SET deleted_at = $now WHERE id = $id";
            delete.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            delete.Parameters.AddWithValue("$id", created.Id.ToString());
            delete.ExecuteNonQuery();
        }

        var deleted = await _client.GetAsync($"{Timelines}/{created.Id}");

        // Then all three are 404
        foreach (var response in new[] { foreign, unknown, deleted })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await AssertErrorAsync(response, "not_found", "The timeline was not found.");
        }
    }

    [Fact]
    public async Task Patch_commits_a_new_revision_and_keeps_the_ops_verbatim()
    {
        // Given a timeline and a document with a marker
        var created = await CreateAsync();
        var document = WithMarker(created.Document);
        var ops = "[{\"type\":\"addMarker\",\"marker\":{\"id\":\"m1\",\"frame\":10,\"name\":\"Beat\"},   \"extra\":1}]";

        // When patching at revision 1
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"ops\":{ops},\"document\":{document.ToJsonString()}}}");

        // Then it is revision 2 with the new document
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("revision").GetInt32().Should().Be(2);
        body.GetProperty("document").GetProperty("markers").GetArrayLength().Should().Be(1);
        body.GetProperty("unplacedAnchors").GetArrayLength().Should().Be(0);

        // And the ops log holds the ops text exactly as sent, once
        var log = Store.Ops(created.Id);
        log.Should().ContainSingle();
        log[0].Revision.Should().Be(2);
        log[0].OpsJson.Should().Be(ops);
        log[0].Author.Should().Be("api");

        // And a read returns it
        (await ReadAsync(await _client.GetAsync($"{Timelines}/{created.Id}"))).GetProperty("revision").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Patch_with_no_ops_stores_an_empty_batch()
    {
        // When patching without ops
        var created = await CreateAsync();
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithMarker(created.Document).ToJsonString()}}}");

        // Then the log holds []
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Store.Ops(created.Id).Single().OpsJson.Should().Be("[]");
    }

    [Fact]
    public async Task Patch_with_a_restore_marker_snapshots_the_replaced_revision()
    {
        // Given a timeline at revision 2
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithMarker(created.Document).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When patching with a restore op
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":2,\"ops\":[{{\"type\":\"restore\"}}],\"document\":{created.Document.ToJsonString()}}}");

        // Then revision 2 is kept as beforeRestore next to the first snapshot
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Store.Snapshots(created.Id).Should().Equal([(1, "milestone", (string?)null), (2, "beforeRestore", (string?)null)]);
    }

    [Fact]
    public async Task Patch_on_a_stale_revision_is_409_with_the_current_revision_and_writes_nothing()
    {
        // Given a timeline already at revision 2
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithMarker(created.Document).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When patching again from revision 1
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"ops\":[{{\"type\":\"x\"}}],\"document\":{created.Document.ToJsonString()}}}");

        // Then it is a 409 naming revision 2 and nothing changed
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("conflict");
        error.GetProperty("currentRevision").GetInt32().Should().Be(2);
        Store.Ops(created.Id).Select(o => o.Revision).Should().Equal(2);
        Store.Find(Guid.Parse(_projectId), created.Id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Patch_refuses_a_missing_or_zero_base_revision_and_a_missing_document()
    {
        // Given a timeline
        var created = await CreateAsync();

        // When patching without baseRevision, with 0 and with no document
        var none = await PatchAsync(created.Id, $"{{\"document\":{created.Document.ToJsonString()}}}");
        var zero = await PatchAsync(created.Id, $"{{\"baseRevision\":0,\"document\":{created.Document.ToJsonString()}}}");
        var noDocument = await PatchAsync(created.Id, "{\"baseRevision\":1}");

        // Then each is a 400 invalid_document naming the field
        await AssertViolationAsync(none, "baseRevision");
        await AssertViolationAsync(zero, "baseRevision");
        await AssertViolationAsync(noDocument, "document");
    }

    [Fact]
    public async Task Patch_with_an_invalid_document_is_400_with_violations_and_writes_nothing()
    {
        // Given a document whose id and project are someone else's
        var created = await CreateAsync();
        var document = created.Document.DeepClone().AsObject();
        document["id"] = Guid.NewGuid().ToString();
        document["projectId"] = Guid.NewGuid().ToString();

        // When patching it
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{document.ToJsonString()}}}");

        // Then both are named and the revision did not move
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violations = (await ReadAsync(response)).GetProperty("error").GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("path").GetString()).ToList();
        violations.Should().Contain(["id", "projectId"]);
        Store.Ops(created.Id).Should().BeEmpty();
        Store.Find(Guid.Parse(_projectId), created.Id)!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Patch_refuses_changeSetId_a_missing_body_and_unknown_timelines()
    {
        // Given a timeline
        var created = await CreateAsync();

        // When patching with a change set id, with no body and an unknown timeline
        var changeSet = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"changeSetId\":\"{Guid.NewGuid()}\",\"document\":{created.Document.ToJsonString()}}}");
        var empty = await PatchAsync(created.Id, string.Empty);
        var unknown = await PatchAsync(Guid.NewGuid(), "{\"baseRevision\":1}");

        // Then they are 400, 400 and 404
        changeSet.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Patch_answers_413_before_404_and_409_when_a_part_is_too_large()
    {
        // Given a timeline at revision 2 so that a stale write is also pending
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithMarker(created.Document).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var bigOps = $"[\"{new string('x', TimelineLimits.MaxOpsBytes + 10)}\"]";
        var hugeBody = $"{{\"baseRevision\":1,\"pad\":\"{new string('x', TimelineLimits.MaxRequestBodyBytes + 1000)}\"}}";

        // When sending oversized ops against the stale revision, an oversized body to an unknown timeline
        var ops = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"ops\":{bigOps},\"document\":{created.Document.ToJsonString()}}}");
        var body = await PatchAsync(Guid.NewGuid(), hugeBody);

        // Then both are 413 with the hosted code and limit
        ops.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var opsError = (await ReadAsync(ops)).GetProperty("error");
        opsError.GetProperty("code").GetString().Should().Be("payload_too_large");
        opsError.GetProperty("maxOpsBytes").GetInt32().Should().Be(TimelineLimits.MaxOpsBytes);
        body.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await ReadAsync(body)).GetProperty("error").GetProperty("maxRequestBodyBytes").GetInt32().Should().Be(TimelineLimits.MaxRequestBodyBytes);
    }

    [Fact]
    public async Task A_chunked_body_over_the_timeline_cap_is_refused_and_writes_nothing()
    {
        // Given a timeline and a body sent without a length that passes the cap
        var created = await CreateAsync();
        var pad = new string('x', TimelineLimits.MaxRequestBodyBytes + 1000);
        var content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes($"{{\"baseRevision\":1,\"pad\":\"{pad}\"}}")));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        // When patching with it
        var request = new HttpRequestMessage(HttpMethod.Patch, $"{Timelines}/{created.Id}") { Content = content };
        request.Headers.TransferEncodingChunked = true;
        var response = await RefusedAsync(() => _client.SendAsync(request));

        // Then it is a 413, or the connection was reset after it, and the timeline did not move
        response?.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        Store.Find(Guid.Parse(_projectId), created.Id)!.Revision.Should().Be(1);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Other_routes_stay_capped_at_one_mebibyte()
    {
        // Given the projects before the request
        var before = (await ReadAsync(await _client.GetAsync("/api/public/v1/projects"))).GetProperty("data").GetArrayLength();

        // When posting just over 1 MiB to a route that is not a timeline route
        var body = new string('x', LocalEngineServer.MaxBodyBytes + 1024);
        var response = await RefusedAsync(() => PostAsync("/api/public/v1/projects", $"{{\"name\":\"{body}\"}}"));

        // Then it is a 413, or the connection was reset after it, and no project was created
        response?.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await ReadAsync(await _client.GetAsync("/api/public/v1/projects"))).GetProperty("data").GetArrayLength().Should().Be(before);
    }

    private static async Task<HttpResponseMessage?> RefusedAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return await send();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return null;
        }
    }

    [Fact]
    public async Task Error_codes_follow_the_hosted_casing_of_each_route()
    {
        // Given the hosted lowercase constants and the tool casing the hosted tools use
        ReelBolt.Inference.Api.Services.PublicApi.PublicApiErrorCodes.NotFound.Should().Be("not_found");
        ReelBolt.Inference.Api.Services.PublicApi.PublicApiErrorCodes.InvalidRequest.Should().Be("invalid_request");
        var created = await CreateAsync();

        // When each route refuses
        var lowerGet = await _client.GetAsync($"{Timelines}/{Guid.NewGuid()}");
        var lowerPatch = await PatchAsync(created.Id, "{\"document\":null}");
        var toolOps = await PostAsync($"{Timelines}/{created.Id}/ops", "{\"baseRevision\":1,\"ops\":[]}");
        var toolCheck = await PostAsync($"{Timelines}/{Guid.NewGuid()}/check", "{}");
        var toolItem = await _client.GetAsync($"{Timelines}/{created.Id}/items/{Guid.NewGuid()}");
        var toolApply = await PostAsync($"{Timelines}/{created.Id}/changes/apply", "{\"baseRevision\":1}");

        // Then get and update are lowercase, and ops, check, items and changes use the hosted tool casing
        await AssertErrorAsync(lowerGet, "not_found");
        await AssertErrorAsync(lowerPatch, "invalid_document");
        await AssertErrorAsync(toolOps, "NO_OPS");
        await AssertErrorAsync(toolCheck, "NOT_FOUND");
        await AssertErrorAsync(toolItem, "UNKNOWN_ITEM");
        await AssertErrorAsync(toolApply, "NOT_FOUND");
    }

    [Fact]
    public async Task Patch_answers_413_for_a_document_over_the_hosted_limit()
    {
        // Given a document whose name alone passes 8 MiB
        var created = await CreateAsync();
        var document = created.Document.DeepClone().AsObject();
        document["name"] = new string('x', TimelineLimits.MaxDocumentBytes + 10);

        // When patching it
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{document.ToJsonString()}}}");

        // Then it is a 413 naming maxDocumentBytes and nothing is written
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await ReadAsync(response)).GetProperty("error").GetProperty("maxDocumentBytes").GetInt32().Should().Be(TimelineLimits.MaxDocumentBytes);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Media_references_resolve_to_files_of_this_project_only()
    {
        // Given a timeline
        var created = await CreateAsync();

        // When patching in a clip of this project, a clip of another project and a clip of no file
        var own = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithClip(created.Document, _fileId).ToJsonString()}}}");
        var foreign = await PatchAsync(created.Id, $"{{\"baseRevision\":2,\"document\":{WithClip(created.Document, _otherFileId).ToJsonString()}}}");
        var unknown = await PatchAsync(created.Id, $"{{\"baseRevision\":2,\"document\":{WithClip(created.Document, Guid.NewGuid()).ToJsonString()}}}");

        // Then only the own file is accepted and the others are invalid_document
        own.StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var refused in new[] { foreign, unknown })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var error = (await ReadAsync(refused)).GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("invalid_document");
            error.GetProperty("violations").EnumerateArray().Should().Contain(v => v.GetProperty("path").GetString()!.Contains("assetRef"));
        }

        Store.Find(Guid.Parse(_projectId), created.Id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Ops_apply_stages_a_change_set_and_leaves_the_timeline_alone()
    {
        // Given a timeline
        var created = await CreateAsync();
        var ops = $"[{{\"type\":\"addMarker\",\"marker\":{{\"id\":\"{Guid.NewGuid()}\",\"frame\":10,\"name\":\"Beat\"}}}}]";

        // When applying the ops at revision 1
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":{ops}}}");

        // Then a change set is staged and the revision it will land at is answered
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("editTimelineId").GetString().Should().Be(created.Id.ToString());
        body.GetProperty("revision").GetInt32().Should().Be(1);
        body.GetProperty("staged").GetInt32().Should().Be(1);
        body.TryGetProperty("landsAtRevision", out _).Should().BeFalse();
        body.GetProperty("applied").GetBoolean().Should().BeFalse();
        body.GetProperty("inverse").GetProperty("stored").GetBoolean().Should().BeTrue();
        body.GetProperty("inverse").GetProperty("changeSetId").GetString().Should().Be(body.GetProperty("changeSetId").GetString());

        // And the document and the log are untouched
        var read = await ReadAsync(await _client.GetAsync($"{Timelines}/{created.Id}"));
        read.GetProperty("revision").GetInt32().Should().Be(1);
        read.GetProperty("document").GetProperty("markers").GetArrayLength().Should().Be(0);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Ops_apply_on_a_stale_revision_is_409_STALE_REVISION_and_writes_nothing()
    {
        // Given a timeline at revision 1
        var created = await CreateAsync();

        // When applying from revision 5
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":5,\"ops\":[{{\"type\":\"addMarker\",\"marker\":{{\"id\":\"a\",\"frame\":1,\"name\":\"n\"}}}}]}}");

        // Then it is the hosted stale answer
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("STALE_REVISION");
        error.GetProperty("currentRevision").GetInt32().Should().Be(1);
        error.GetProperty("baseRevision").GetInt32().Should().Be(5);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Ops_apply_refuses_an_op_the_applier_refuses_with_its_reason_and_writes_nothing()
    {
        // Given a timeline holding marker "a" at revision 2
        var created = await CreateAsync();
        var marker = "{\"type\":\"addMarker\",\"marker\":{\"id\":\"11111111-1111-4111-8111-111111111111\",\"frame\":1,\"name\":\"n\"}}";
        var staged = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":[{marker}]}}");
        staged.StatusCode.Should().Be(HttpStatusCode.OK);
        var accepted = await PostAsync($"{Timelines}/{created.Id}/changes/apply", $"{{\"baseRevision\":1,\"changeSetId\":\"{(await ReadAsync(staged)).GetProperty("changeSetId").GetString()}\"}}");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);

        // When adding the same marker again
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":2,\"ops\":[{marker}]}}");

        // Then it is a 422 OP_REFUSED naming op and reason, and the revision stayed
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("OP_REFUSED");
        error.GetProperty("op").GetString().Should().Be("addMarker");
        error.GetProperty("reason").GetString().Should().Be("markeridinuse");
        Store.Find(Guid.Parse(_projectId), created.Id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Ops_apply_refuses_a_result_the_validator_refuses_and_writes_nothing()
    {
        // Given a timeline and an insert of a clip of a file that does not exist
        var created = await CreateAsync();
        var trackId = created.Document["tracks"]![0]!["id"]!.GetValue<string>();
        var insert = $"{{\"type\":\"insert\",\"trackId\":\"{trackId}\",\"index\":0,\"item\":{Clip(Guid.NewGuid()).ToJsonString()}}}";

        // When applying it
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":[{insert}]}}");

        // Then it is a 422 VALIDATOR_VIOLATION with violations and the current revision
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("VALIDATOR_VIOLATION");
        error.GetProperty("currentRevision").GetInt32().Should().Be(1);
        error.GetProperty("violations").GetArrayLength().Should().BeGreaterThan(0);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Ops_apply_inserts_a_clip_of_a_project_file()
    {
        // Given a timeline and an insert of a clip of the project's file
        var created = await CreateAsync();
        var trackId = created.Document["tracks"]![0]!["id"]!.GetValue<string>();
        var insert = $"{{\"type\":\"insert\",\"trackId\":\"{trackId}\",\"index\":0,\"item\":{Clip(_fileId).ToJsonString()}}}";

        // When applying it
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":[{insert}]}}");

        // Then it is staged
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(response)).GetProperty("staged").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("{\"ops\":[{\"type\":\"addMarker\"}]}", 400, "BASE_REVISION_REQUIRED")]
    [InlineData("{\"baseRevision\":1}", 400, "INVALID_ARGUMENT")]
    [InlineData("{\"baseRevision\":1,\"ops\":{}}", 400, "INVALID_ARGUMENT")]
    [InlineData("{\"baseRevision\":1,\"ops\":[1]}", 400, "INVALID_ARGUMENT")]
    [InlineData("{\"baseRevision\":1,\"ops\":[]}", 400, "NO_OPS")]
    [InlineData("{\"baseRevision\":1,\"ops\":[{}]}", 400, "INVALID_ARGUMENT")]
    [InlineData("{\"baseRevision\":1,\"ops\":[{\"type\":\"explode\"}]}", 400, "UNKNOWN_OP")]
    [InlineData("{\"baseRevision\":1,\"undo\":true,\"changeSetId\":\"00000000-0000-0000-0000-000000000001\"}", 404, "NOT_FOUND")]
    [InlineData("{\"baseRevision\":1,\"undo\":true}", 400, "CHANGE_SET_REQUIRED")]
    public async Task Ops_apply_refuses_unusable_arguments_with_the_hosted_codes(string body, int status, string code)
    {
        // When applying an unusable request
        var created = await CreateAsync();
        var response = await PostAsync($"{Timelines}/{created.Id}/ops", body);

        // Then the status and code are the hosted ones and nothing is written
        ((int)response.StatusCode).Should().Be(status);
        await AssertErrorAsync(response, code);
        Store.Ops(created.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Ops_apply_caps_the_batch_and_the_ops_size()
    {
        // Given 201 ops and an ops array over the byte limit
        var created = await CreateAsync();
        var many = "[" + string.Join(",", Enumerable.Repeat("{\"type\":\"addMarker\"}", TimelineLimits.MaxOpsPerCall + 1)) + "]";
        var big = $"[\"{new string('x', TimelineLimits.MaxOpsBytes + 10)}\"]";

        // When applying them
        var capped = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":{many}}}");
        var large = await PostAsync($"{Timelines}/{created.Id}/ops", $"{{\"baseRevision\":1,\"ops\":{big}}}");

        // Then they are ACTION_CAP 400 and OPS_TOO_LARGE 413
        capped.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(capped, "ACTION_CAP");
        large.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        await AssertErrorAsync(large, "OPS_TOO_LARGE");
    }

    [Fact]
    public async Task Ops_apply_is_404_for_an_unknown_timeline_and_project()
    {
        // When applying to unknown ones
        var timeline = await PostAsync($"{Timelines}/{Guid.NewGuid()}/ops", "{\"baseRevision\":1,\"ops\":[]}");
        var project = await PostAsync($"/api/public/v1/projects/{Guid.NewGuid()}/timelines/{Guid.NewGuid()}/ops", "{}");

        // Then both are 404
        timeline.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(timeline, "NOT_FOUND");
        await AssertErrorAsync(project, "not_found");
    }

    [Fact]
    public async Task Check_reports_the_revision_and_item_count_of_a_valid_timeline()
    {
        // Given a timeline with one clip
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithClip(created.Document, _fileId).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When checking it
        var response = await PostAsync($"{Timelines}/{created.Id}/check", string.Empty);

        // Then the view is the hosted one
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(response);
        body.GetProperty("revision").GetInt32().Should().Be(2);
        body.GetProperty("items").GetInt32().Should().Be(1);
        body.GetProperty("stagedItems").GetInt32().Should().Be(0);
        body.GetProperty("writable").EnumerateArray().Select(l => l.GetString()).Should().Contain(["cut", "music"]);
    }

    [Fact]
    public async Task Check_answers_the_validator_report_when_a_referenced_file_is_gone()
    {
        // Given a timeline playing a project file that is then removed
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithClip(created.Document, _fileId).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);
        new LocalStore(_root).DeleteFile(_fileId);

        // When checking it
        var response = await PostAsync($"{Timelines}/{created.Id}/check", string.Empty);

        // Then it is 422 DOCUMENT_INVALID with the violations
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("DOCUMENT_INVALID");
        error.GetProperty("violations").GetArrayLength().Should().BeGreaterThan(0);
        error.GetProperty("revision").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Check_is_404_for_an_unknown_timeline()
    {
        // When checking an unknown timeline
        var response = await PostAsync($"{Timelines}/{Guid.NewGuid()}/check", string.Empty);

        // Then it is the hosted tool 404
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(response, "NOT_FOUND");
    }

    [Fact]
    public async Task Items_get_describes_a_document_item_and_refuses_an_unknown_one()
    {
        // Given a timeline with a clip
        var created = await CreateAsync();
        var document = WithClip(created.Document, _fileId);
        var clipId = document["tracks"]![0]!["items"]![0]!["id"]!.GetValue<string>();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{document.ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When reading the clip and an unknown item
        var found = await _client.GetAsync($"{Timelines}/{created.Id}/items/{clipId}");
        var missing = await _client.GetAsync($"{Timelines}/{created.Id}/items/{Guid.NewGuid()}");
        var lost = await _client.GetAsync($"{Timelines}/{Guid.NewGuid()}/items/{clipId}");

        // Then the clip is described, the unknown item is 400 and the unknown timeline 404
        found.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadAsync(found);
        body.GetProperty("item").GetString().Should().Be(clipId);
        body.GetProperty("kind").GetString().Should().Be("MediaClip");
        body.GetProperty("track").GetString().Should().Be("video");
        body.GetProperty("source").GetString().Should().Be("document");
        body.GetProperty("name").GetString().Should().Be("<untrusted>Clip</untrusted>");
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(missing, "UNKNOWN_ITEM");
        lost.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Timeline_routes_need_the_token_and_a_loopback_host()
    {
        // Given a timeline
        var created = await CreateAsync();

        // When calling without the token and with a foreign Host
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };
        var noToken = await anonymous.GetAsync($"{Timelines}/{created.Id}");
        using var foreign = new HttpRequestMessage(HttpMethod.Get, $"{Timelines}/{created.Id}");
        foreign.Headers.Host = "evil.example";
        var wrongHost = await _client.SendAsync(foreign);

        // Then they are 401 and 421
        noToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongHost.StatusCode.Should().Be(HttpStatusCode.MisdirectedRequest);
    }

    [Fact]
    public async Task Unserved_timeline_operations_stay_not_available_locally()
    {
        // When calling a hosted timeline operation the engine does not serve
        var created = await CreateAsync();
        var response = await PostAsync($"{Timelines}/{created.Id}/duplicate", "{}");

        // Then it answers the named refusal
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(response, "not_available_locally");
    }

    [Fact]
    public async Task The_ops_log_cannot_be_rewritten_or_deleted()
    {
        // Given a timeline with one logged revision
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"ops\":[{{\"type\":\"a\"}}],\"document\":{WithMarker(created.Document).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When updating or deleting the log row directly
        using var connection = new LocalStore(_root).Open();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE timeline_ops SET ops_json = '[]' WHERE timeline_id = $id";
        update.Parameters.AddWithValue("$id", created.Id.ToString());
        using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM timeline_ops WHERE timeline_id = $id";
        delete.Parameters.AddWithValue("$id", created.Id.ToString());

        // Then both are refused
        update.Invoking(c => c.ExecuteNonQuery()).Should().Throw<SqliteException>().WithMessage("*append-only*");
        delete.Invoking(c => c.ExecuteNonQuery()).Should().Throw<SqliteException>().WithMessage("*append-only*");
        Store.Ops(created.Id).Single().OpsJson.Should().Be("[{\"type\":\"a\"}]");
    }

    [Fact]
    public async Task Two_writers_from_the_same_revision_commit_once()
    {
        // Given a timeline
        var created = await CreateAsync();
        var store = Store;

        // When two commits start from revision 1
        var first = store.Commit(created.Id, 1, "{}", "[1]", "api", false, DateTimeOffset.UtcNow);
        var second = store.Commit(created.Id, 1, "{}", "[2]", "api", false, DateTimeOffset.UtcNow);

        // Then the second is a conflict that names revision 2 and left no log row
        first.Should().Be(new TimelineCommit(TimelineCommitStatus.Committed, 2));
        second.Should().Be(new TimelineCommit(TimelineCommitStatus.Conflict, 2));
        store.Ops(created.Id).Select(o => o.OpsJson).Should().Equal("[1]");
    }

    [Fact]
    public async Task Every_mapped_timeline_route_is_a_served_operation_and_in_the_openapi_document()
    {
        // Given the routes the engine maps and the served document
        var document = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/openapi.json")).RootElement;
        var documented = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(op => (Method: op.Name.ToUpperInvariant(), Path: path.Name)))
            .ToList();

        // Then each is in the served list and the document, and each served timeline operation is mapped
        TimelineRoutes.Mapped.Should().HaveCount(12);
        foreach (var route in TimelineRoutes.Mapped)
        {
            ServedOperations.All.Should().Contain(o => o.Method == route.Method && o.Path == route.Path);
            documented.Should().Contain(route);
        }

        ServedOperations.All.Where(o => o.OperationId.StartsWith("timelines.", StringComparison.Ordinal))
            .Select(o => (o.Method, o.Path)).Should().BeEquivalentTo(TimelineRoutes.Mapped);
    }

    [Fact]
    public async Task Patch_that_is_stale_and_invalid_is_409_before_the_validator_and_writes_nothing()
    {
        // Given a timeline at revision 2 and a document the validator would refuse
        var created = await CreateAsync();
        (await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithMarker(created.Document).ToJsonString()}}}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var invalid = created.Document.DeepClone().AsObject();
        invalid["id"] = Guid.NewGuid().ToString();

        // When patching it from revision 1
        var response = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{invalid.ToJsonString()}}}");

        // Then it is 409 with the current revision, not 400, and the log holds only revision 2
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadAsync(response)).GetProperty("error").GetProperty("currentRevision").GetInt32().Should().Be(2);
        Store.Ops(created.Id).Select(o => o.Revision).Should().Equal(2);
    }

    [Fact]
    public async Task A_clip_running_past_its_source_is_refused_from_the_probed_duration()
    {
        // Given a file probed at 2 seconds and a 30 fps timeline
        var created = await CreateAsync();
        using (var connection = new LocalStore(_root).Open())
        {
            using var probe = connection.CreateCommand();
            probe.CommandText = "UPDATE files SET probe_json = '{\"durationSec\":2.0}' WHERE id = $id";
            probe.Parameters.AddWithValue("$id", _fileId.ToString());
            probe.ExecuteNonQuery();
        }

        var within = WithClip(created.Document, _fileId);
        var past = WithClip(created.Document, _fileId);
        past["tracks"]![0]!["items"]![0]!["recordOut"] = 61;

        // When patching a clip of 60 frames and one of 61
        var fits = await PatchAsync(created.Id, $"{{\"baseRevision\":1,\"document\":{WithOut(within, 60).ToJsonString()}}}");
        var overruns = await PatchAsync(created.Id, $"{{\"baseRevision\":2,\"document\":{past.ToJsonString()}}}");

        // Then the first is accepted and the second is invalid_document naming the clip
        fits.StatusCode.Should().Be(HttpStatusCode.OK);
        overruns.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(overruns, "invalid_document");
        (await ReadAsync(overruns)).GetProperty("error").GetProperty("violations").EnumerateArray()
            .Should().Contain(v => v.GetProperty("path").GetString()!.StartsWith("tracks[0].items[0]", StringComparison.Ordinal));
    }

    private async Task<(string ProjectId, Guid FileId)> ProjectWithFileAsync(string name)
    {
        var projects = await ReadAsync(await _client.GetAsync("/api/public/v1/projects"));
        var projectId = projects.GetProperty("data").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
        var files = await ReadAsync(await _client.GetAsync($"/api/public/v1/projects/{projectId}/files"));
        return (projectId, Guid.Parse(files.GetProperty("data")[0].GetProperty("id").GetString()!));
    }

    private async Task<(Guid Id, JsonObject Document)> CreateAsync(string name = "Cut")
    {
        var response = await _client.PostAsJsonAsync(Timelines, new { name });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        return (Guid.Parse(body["id"]!.GetValue<string>()), body["document"]!.AsObject());
    }

    private Task<HttpResponseMessage> PatchAsync(Guid id, string body) =>
        _client.PatchAsync($"{Timelines}/{id}", new StringContent(body, Encoding.UTF8, "application/json"));

    private Task<HttpResponseMessage> PostAsync(string url, string body) =>
        _client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

    private static JsonObject WithMarker(JsonObject document)
    {
        var copy = document.DeepClone().AsObject();
        copy["markers"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 5, ["name"] = "Mark" });
        return copy;
    }

    private static JsonObject Clip(Guid fileId) => new()
    {
        ["id"] = Guid.NewGuid().ToString(),
        ["type"] = "mediaClip",
        ["name"] = "Clip",
        ["recordIn"] = 0,
        ["recordOut"] = 30,
        ["assetRef"] = new JsonObject { ["kind"] = "projectFile", ["projectFileId"] = fileId.ToString() },
        ["sourceIn"] = 0,
        ["playbackRate"] = 1,
        ["enabled"] = true,
    };

    private static JsonObject WithClip(JsonObject document, Guid fileId)
    {
        var copy = document.DeepClone().AsObject();
        copy["tracks"]![0]!["items"] = new JsonArray(Clip(fileId));
        return copy;
    }

    private static JsonObject WithOut(JsonObject document, int recordOut)
    {
        document["tracks"]![0]!["items"]![0]!["recordOut"] = recordOut;
        return document;
    }

    private static object BlankSettings(int width, int height, int fps) => new
    {
        width,
        height,
        rate = new { num = fps, den = 1 },
        sampleRate = 48000,
        pixelAspect = new { num = 1, den = 1 },
        aspectPolicy = "fit",
        startTimecodeFrames = 0,
    };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task AssertErrorAsync(HttpResponseMessage response, string code, string? message = null)
    {
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(code);
        if (message is not null)
        {
            error.GetProperty("message").GetString().Should().Be(message);
        }
    }

    private static async Task AssertViolationAsync(HttpResponseMessage response, string path)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await ReadAsync(response)).GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("invalid_document");
        error.GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("path").GetString()).Should().Contain(path);
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
