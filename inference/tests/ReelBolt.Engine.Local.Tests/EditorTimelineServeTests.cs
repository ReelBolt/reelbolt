using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class EditorTimelineServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ed-" + Guid.NewGuid().ToString("N"));
    private string _root = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _bearer = null!;
    private HttpClient _cookie = null!;
    private string _projectId = null!;
    private string _otherProjectId = null!;

    private string Edit => $"/api/v1/projects/{_projectId}/edit-timelines";

    private string Public => $"/api/public/v1/projects/{_projectId}/timelines";

    private LocalStore Local => new(_root);

    private TimelineStore Rows => new(Local);

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        var ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(ui, "editor", "local", "index.html"), "<html></html>");
        foreach (var name in new[] { "trip", "other" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
            await File.WriteAllTextAsync(Path.Combine(_root, name, "clip.mp4"), "0123456789");
        }

        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, uiDirectory: ui);
        _bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var projects = JsonNode.Parse(await _bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _projectId = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
        _otherProjectId = projects.Single(p => p!["name"]!.GetValue<string>() == "other")!["id"]!.GetValue<string>();
    }

    public async Task DisposeAsync()
    {
        _bearer.Dispose();
        _cookie.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Public_list_is_newest_first_with_id_tie_break_and_hides_deleted()
    {
        // Given three timelines where two share one updated time, and a deleted one
        var older = await CreateAsync("Older");
        var tiedHigh = await CreateAsync("TiedHigh");
        var tiedLow = await CreateAsync("TiedLow");
        var newest = await CreateAsync("Newest");
        var gone = await CreateAsync("Gone");
        var tied = new[] { tiedHigh, tiedLow }.Order(Comparer<Guid>.Create((a, b) => string.CompareOrdinal(a.ToString("D"), b.ToString("D")))).ToArray();
        SetUpdated(older, "2026-01-01T00:00:00.0000000+00:00");
        SetUpdated(tied[0], "2026-02-01T00:00:00.0000000+00:00");
        SetUpdated(tied[1], "2026-02-01T00:00:00.0000000+00:00");
        SetUpdated(newest, "2026-03-01T00:00:00.0000000+00:00");
        Delete(gone, DateTimeOffset.UtcNow);

        // When listing through the public route
        var response = await _bearer.GetAsync(Public);

        // Then it is updatedAt descending, ties by id ascending, deleted excluded, with the four documented fields
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!.AsArray();
        data.Select(d => d!["id"]!.GetValue<string>()).Should().Equal(newest.ToString("D"), tied[0].ToString("D"), tied[1].ToString("D"), older.ToString("D"));
        data[0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("id", "name", "revision", "updatedAt");
    }

    [Fact]
    public async Task Public_list_is_project_scoped_and_unknown_projects_are_404()
    {
        // Given a timeline in each project
        await CreateAsync("Mine");
        await _bearer.PostAsync($"/api/public/v1/projects/{_otherProjectId}/timelines", Json("{\"name\":\"Theirs\"}"));

        // When listing each project and an unknown one
        var mine = JsonNode.Parse(await _bearer.GetStringAsync(Public))!["data"]!.AsArray();
        var unknown = await _bearer.GetAsync($"/api/public/v1/projects/{Guid.NewGuid()}/timelines");

        // Then only the project's own is listed and the unknown project is the public envelope 404
        mine.Select(d => d!["name"]!.GetValue<string>()).Should().Equal("Mine");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>().Should().Be("not_found");
    }

    [Fact]
    public async Task Public_list_is_not_in_the_openapi_document_and_refuses_the_cookie()
    {
        // When reading the openapi document and listing with the UI cookie only
        var openapi = await _bearer.GetStringAsync(LocalEngineServer.OpenApiPath);
        var cookieOnly = await _cookie.GetAsync(Public);

        // Then the list is not an advertised operation and the cookie opens nothing
        openapi.Should().NotContain("timelines.list");
        ServedOperations.All.Should().NotContain(o => o.OperationId == "timelines.list");
        cookieOnly.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Editor_list_matches_the_fixture_shape_newest_first()
    {
        // Given two timelines with distinct update times
        var first = await CreateAsync("First");
        var second = await CreateAsync("Second");
        SetUpdated(first, "2026-01-01T00:00:00.0000000+00:00");
        SetUpdated(second, "2026-02-01T00:00:00.0000000+00:00");

        // When listing through the editor route
        var response = await _cookie.GetAsync(Edit);

        // Then it is a bare array, newest first, shaped as the fixture and without a deletedAt
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        body.Select(t => t!["name"]!.GetValue<string>()).Should().Equal("Second", "First");
        AssertShape(body[0]!, Fixture("edit-timelines.json")[0]!, optional: ["deletedAt", "purgesAt"]);
        body[0]!.AsObject().ContainsKey("deletedAt").Should().BeFalse();
        body[0]!["seedStepResultId"].Should().BeNull();
    }

    [Fact]
    public async Task Editor_list_breaks_equal_update_times_by_id()
    {
        // Given six timelines with the same update time
        for (var i = 0; i < 6; i++)
        {
            SetUpdated(await CreateAsync("T" + i), "2026-02-01T00:00:00.0000000+00:00");
        }

        // When listing
        var body = JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray();

        // Then ids ascend within the tie
        var ids = body.Select(t => t!["id"]!.GetValue<string>()).ToList();
        ids.Should().Equal(ids.OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Editor_list_state_deleted_shows_only_recent_deleted_of_this_project()
    {
        // Given one live, one freshly deleted, one deleted beyond the trash window and one deleted in another project
        var live = await CreateAsync("Live");
        var fresh = await CreateAsync("Fresh");
        var old = await CreateAsync("Old");
        var foreign = Guid.Parse(JsonNode.Parse(await (await _bearer.PostAsync($"/api/public/v1/projects/{_otherProjectId}/timelines", Json("{\"name\":\"Foreign\"}"))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>());
        Delete(fresh, DateTimeOffset.UtcNow.AddDays(-1));
        Delete(old, DateTimeOffset.UtcNow - TimelineStore.TrashWindow - TimeSpan.FromDays(1));
        Delete(foreign, DateTimeOffset.UtcNow);

        // When listing the trash and the live list
        var trash = JsonNode.Parse(await _cookie.GetStringAsync(Edit + "?state=deleted"))!.AsArray();
        var liveList = JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray();

        // Then the trash holds only the fresh one with deletedAt and purgesAt, and the live list only the live one
        trash.Select(t => t!["id"]!.GetValue<string>()).Should().Equal(fresh.ToString("D"));
        trash[0]!["deletedAt"].Should().NotBeNull();
        trash[0]!["purgesAt"].Should().NotBeNull();
        liveList.Select(t => t!["id"]!.GetValue<string>()).Should().Equal(live.ToString("D"));
    }

    [Fact]
    public async Task Editor_get_matches_the_fixture_shape_and_is_flat_on_refusals()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");

        // When reading it, another project's id, a deleted one and an unknown project
        var found = await _cookie.GetAsync($"{Edit}/{id}");
        var wrongProject = await _cookie.GetAsync($"/api/v1/projects/{_otherProjectId}/edit-timelines/{id}");
        var missing = await _cookie.GetAsync($"{Edit}/{Guid.NewGuid()}");
        var noProject = await _cookie.GetAsync($"/api/v1/projects/{Guid.NewGuid()}/edit-timelines/{id}");

        // Then the answer has the fixture shape with canEdit true and the refusals are flat 404s
        found.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await found.Content.ReadAsStringAsync())!;
        AssertShape(body, Fixture("edit-timeline.json"), opaque: ["document"]);
        body["canEdit"]!.GetValue<bool>().Should().BeTrue();
        body["unplacedAnchors"]!.AsArray().Should().BeEmpty();
        body["seedStepResultId"].Should().BeNull();
        foreach (var refusal in new[] { wrongProject, missing, noProject })
        {
            await AssertFlat(refusal, HttpStatusCode.NotFound, "not_found");
        }

        Delete(id, DateTimeOffset.UtcNow);
        await AssertFlat(await _cookie.GetAsync($"{Edit}/{id}"), HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Patch_commits_one_revision_and_answers_the_get_shape()
    {
        // Given a timeline at revision 1
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);

        // When patching with a marker added
        var response = await PatchAsync(id, Body(1, WithMarker(document), "[{\"type\":\"addMarker\"}]"));

        // Then it is revision 2, shaped as a GET, with one ops row and one revision stored
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["revision"]!.GetValue<int>().Should().Be(2);
        AssertShape(body, Fixture("edit-timeline.json"), opaque: ["document"]);
        body["canEdit"]!.GetValue<bool>().Should().BeTrue();
        body["document"]!["markers"]!.AsArray().Should().HaveCount(1);
        Rows.Ops(id).Select(o => (o.Revision, o.OpsJson)).Should().Equal([(2, "[{\"type\":\"addMarker\"}]")]);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Patch_on_a_stale_revision_is_the_flat_409_and_writes_nothing()
    {
        // Given a timeline moved to revision 2
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        (await PatchAsync(id, Body(1, WithMarker(document), "[]"))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When patching again from revision 1, with a document that is also invalid
        var broken = WithMarker(document);
        broken["id"] = Guid.NewGuid().ToString();
        var response = await PatchAsync(id, Body(1, broken, "[]"));

        // Then it is the 409 of the fixture with currentRevision 2 before any validation, and nothing was written
        await AssertFlat(response, HttpStatusCode.Conflict, "conflict");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["currentRevision"]!.GetValue<int>().Should().Be(2);
        AssertShape(body, Fixture("patch-conflict.json"), optional: ["code", "message"]);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(2);
        Rows.Ops(id).Should().HaveCount(1);
    }

    [Fact]
    public async Task Patch_with_an_invalid_document_is_a_bare_violation_array_and_writes_nothing()
    {
        // Given a timeline and a document that names another timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        document["id"] = Guid.NewGuid().ToString();

        // When patching it
        var response = await PatchAsync(id, Body(1, document, "[]"));

        // Then it is a 400 array of {path,message} and the timeline is untouched
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violations = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
        violations.Should().NotBeEmpty();
        violations.Select(v => v!["path"]!.GetValue<string>()).Should().Contain("id");
        violations.Should().OnlyContain(v => v!["message"]!.GetValue<string>().Length > 0);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
        Rows.Ops(id).Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"ops\":[],\"document\":null}", "baseRevision")]
    [InlineData("{\"baseRevision\":1,\"ops\":[]}", "document")]
    public async Task Patch_without_baseRevision_or_document_is_a_violation_array(string body, string path)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");

        // When patching a body that lacks one of them
        var response = await _cookie.SendAsync(Write(HttpMethod.Patch, $"{Edit}/{id}", body));

        // Then the 400 array names the missing field
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()[0]!["path"]!.GetValue<string>().Should().Be(path);
    }

    [Fact]
    public async Task Patch_over_the_ops_cap_is_413_before_the_stale_check_and_writes_nothing()
    {
        // Given a timeline and ops over 1 MiB, sent from a stale revision
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var ops = "[\"" + new string('x', TimelineLimits.MaxOpsBytes) + "\"]";

        // When patching
        var response = await PatchAsync(id, Body(99, document, ops));

        // Then it is the flat 413 with the cap
        await AssertFlat(response, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["maxOpsBytes"]!.GetValue<int>().Should().Be(TimelineLimits.MaxOpsBytes);
        Rows.Ops(id).Should().BeEmpty();
    }

    [Fact]
    public async Task Patch_over_the_body_cap_is_413_and_a_document_over_8_MiB_is_413()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        document["name"] = new string('n', TimelineLimits.MaxDocumentBytes + 10);

        // When patching a huge document and a body over the whole cap
        var huge = await PatchAsync(id, Body(1, document, "[]"));
        var over = await _cookie.SendAsync(Write(HttpMethod.Patch, $"{Edit}/{id}", new string(' ', TimelineLimits.MaxRequestBodyBytes + 10)));

        // Then both are flat 413s and nothing was written
        await AssertFlat(huge, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        await AssertFlat(over, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
    }

    [Fact]
    public async Task Patch_of_another_projects_timeline_or_a_deleted_one_is_404_and_writes_nothing()
    {
        // Given a timeline, and the same id addressed through the other project
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);

        // When patching through the other project and after deleting
        var wrong = await _cookie.SendAsync(Write(HttpMethod.Patch, $"/api/v1/projects/{_otherProjectId}/edit-timelines/{id}", Body(1, document, "[]").ToJsonString()));
        Delete(id, DateTimeOffset.UtcNow);
        var deleted = await PatchAsync(id, Body(1, document, "[]"));

        // Then both are flat 404s and no ops row exists
        await AssertFlat(wrong, HttpStatusCode.NotFound, "not_found");
        await AssertFlat(deleted, HttpStatusCode.NotFound, "not_found");
        Rows.Ops(id).Should().BeEmpty();
    }

    [Fact]
    public async Task Patch_with_a_change_set_id_accepts_the_set_in_the_same_commit()
    {
        // Given a pending set staged against revision 1
        var id = await CreateAsync("Cut");
        var set = await StageAsync(id, 1);
        var document = await DocumentAsync(id);

        // When saving with the set id
        var response = await PatchAsync(id, Body(1, WithMarker(document), "[]", set));

        // Then the set is accepted and the timeline is at revision 2
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = new ChangeSetStore(Local, Rows).Find(id, set)!;
        stored.Status.Should().Be("accepted");
        stored.DecidedBy.Should().Be("api");
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Patch_with_a_stale_or_foreign_change_set_saves_without_accepting_it()
    {
        // Given a set of another timeline and a set staged against a revision the timeline has since left
        var id = await CreateAsync("Cut");
        var other = await CreateAsync("Other");
        var foreign = await StageAsync(other, 1);
        var document = await DocumentAsync(id);

        // When saving with the foreign set id
        var response = await PatchAsync(id, Body(1, WithMarker(document), "[]", foreign));

        // Then the document is saved and the foreign set stays pending
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        new ChangeSetStore(Local, Rows).Find(other, foreign)!.Status.Should().Be("pending");
    }

    [Fact]
    public async Task Patch_with_a_malformed_change_set_id_or_seen_is_a_flat_400_and_writes_nothing()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var badId = Body(1, document, "[]");
        badId["changeSetId"] = "not-a-guid";
        var badSeen = Body(1, document, "[]", Guid.NewGuid());
        badSeen["changeSetSeen"] = "many";

        // When patching them
        var first = await PatchAsync(id, badId);
        var second = await PatchAsync(id, badSeen);

        // Then both are invalid_request and nothing was written
        await AssertFlat(first, HttpStatusCode.BadRequest, "invalid_request");
        await AssertFlat(second, HttpStatusCode.BadRequest, "invalid_request");
        Rows.Ops(id).Should().BeEmpty();
    }

    [Fact]
    public async Task The_public_patch_still_refuses_a_change_set_id()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);

        // When patching the public route with a changeSetId
        var response = await _bearer.PatchAsync($"{Public}/{id}", Json(Body(1, document, "[]", Guid.NewGuid()).ToJsonString()));

        // Then it is the public envelope 400
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>().Should().Be("invalid_request");
    }

    [Fact]
    public async Task Editor_and_public_patch_share_one_validator_and_one_store()
    {
        // Given a timeline written through the editor route
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        (await PatchAsync(id, Body(1, WithMarker(document), "[]"))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When the public route patches from the stale revision and reads it back
        var stale = await _bearer.PatchAsync($"{Public}/{id}", Json(Body(1, document, "[]").ToJsonString()));
        var read = JsonNode.Parse(await _bearer.GetStringAsync($"{Public}/{id}"))!;

        // Then the public side sees the revision the editor wrote and refuses the stale write
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(await stale.Content.ReadAsStringAsync())!["error"]!["currentRevision"]!.GetValue<int>().Should().Be(2);
        read["revision"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task History_matches_the_fixture_shape_pages_and_lists_restorable_revisions()
    {
        // Given a timeline at revision 3
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        await PatchAsync(id, Body(1, WithMarker(document), "[{\"type\":\"a\"}]"));
        await PatchAsync(id, Body(2, WithMarker(document), "[{\"type\":\"b\"}]"));

        // When reading history, a page before 3 and with limit 1
        var all = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/history"))!;
        var before = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/history?before=3"))!;
        var one = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/history?limit=1"))!;

        // Then entries are newest first with ops and hasSnapshot, and the current revision is restorable
        AssertShape(all, Fixture("edit-timeline-history.json"), opaque: ["entries"]);
        all["id"]!.GetValue<string>().Should().Be(id.ToString("D"));
        all["currentRevision"]!.GetValue<int>().Should().Be(3);
        all["entries"]!.AsArray().Select(e => e!["revision"]!.GetValue<int>()).Should().Equal(3, 2);
        all["entries"]![0]!["ops"]![0]!["type"]!.GetValue<string>().Should().Be("b");
        all["entries"]![0]!["hasSnapshot"]!.GetValue<bool>().Should().BeTrue();
        all["entries"]![1]!["hasSnapshot"]!.GetValue<bool>().Should().BeFalse();
        AssertShape(all["entries"]![0]!, new JsonObject { ["revision"] = 1, ["createdAt"] = "x", ["ops"] = new JsonArray(), ["hasSnapshot"] = true }, opaque: ["ops"]);
        all["restorableRevisions"]!.AsArray().Select(r => r!.GetValue<int>()).Should().Equal(1, 3);
        before["entries"]!.AsArray().Select(e => e!["revision"]!.GetValue<int>()).Should().Equal(2);
        one["entries"]!.AsArray().Select(e => e!["revision"]!.GetValue<int>()).Should().Equal(3);
    }

    [Theory]
    [InlineData("limit=abc")]
    [InlineData("before=-")]
    public async Task History_refuses_non_numeric_paging_flat(string query)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");

        // When asking with a bad page parameter
        var response = await _cookie.GetAsync($"{Edit}/{id}/history?{query}");

        // Then it is a flat 400
        await AssertFlat(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task History_and_versions_of_another_projects_timeline_are_404()
    {
        // Given a timeline of this project
        var id = await CreateAsync("Cut");

        // When asking through the other project
        var history = await _cookie.GetAsync($"/api/v1/projects/{_otherProjectId}/edit-timelines/{id}/history");
        var versions = await _cookie.GetAsync($"/api/v1/projects/{_otherProjectId}/edit-timelines/{id}/versions");

        // Then both are flat 404s
        await AssertFlat(history, HttpStatusCode.NotFound, "not_found");
        await AssertFlat(versions, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Versions_match_the_fixture_shape_newest_revision_first()
    {
        // Given a timeline with a beforeRestore snapshot at revision 1 on top of the milestone
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        await PatchAsync(id, Body(1, WithMarker(document), "[{\"type\":\"restore\",\"revision\":1}]"));
        await PatchAsync(id, Body(2, WithMarker(document), "[{\"type\":\"restore\",\"revision\":1}]"));

        // When listing versions
        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/versions"))!;

        // Then every version has the fixture keys and the list is newest revision first with known causes
        var versions = body["versions"]!.AsArray();
        versions.Should().NotBeEmpty();
        foreach (var version in versions)
        {
            AssertShape(version!, Fixture("edit-timeline-versions.json")["versions"]![0]!, optional: ["name", "expiresAt", "createdByName", "actorKind"]);
        }

        versions.Select(v => v!["revision"]!.GetValue<int>()).Should().BeInDescendingOrder();
        versions.Select(v => v!["cause"]!.GetValue<string>()).Should().OnlyContain(c => c == "milestone" || c == "beforeRestore");
    }

    [Fact]
    public async Task Preferences_default_to_the_fixture_then_round_trip_per_engine()
    {
        // When reading before anything is stored
        var empty = JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!;

        // Then it is the fixture
        JsonNode.DeepEquals(empty, Fixture("editor-preferences.json")).Should().BeTrue();

        // When saving a keymap and a layout, and reading again
        var saved = await _cookie.SendAsync(Write(HttpMethod.Put, "/api/v1/editor/preferences", "{\"keymap\":{\"timeline.blade\":\"b\"},\"layouts\":[{\"name\":\"Wide\",\"panels\":[1]}]}"));
        var read = JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!;

        // Then the answer and the read agree and updatedAt is set
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        read["keymap"]!["timeline.blade"]!.GetValue<string>().Should().Be("b");
        read["layouts"]![0]!["name"]!.GetValue<string>().Should().Be("Wide");
        read["updatedAt"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        AssertShape(read, Fixture("editor-preferences.json"), opaque: ["keymap", "layouts"], nullable: ["updatedAt"]);
    }

    [Theory]
    [InlineData("{\"keymap\":[],\"layouts\":[]}")]
    [InlineData("{\"keymap\":{\"bad key!\":\"b\"},\"layouts\":[]}")]
    [InlineData("{\"keymap\":{\"a\":\"this chord is far too long to be a chord\"},\"layouts\":[]}")]
    [InlineData("{\"keymap\":{},\"layouts\":{}}")]
    [InlineData("{\"keymap\":{},\"layouts\":[{\"noName\":1}]}")]
    [InlineData("{\"keymap\":{}}")]
    [InlineData("[]")]
    public async Task Preferences_refuse_a_bad_shape_flat_and_store_nothing(string body)
    {
        // When saving a body of the wrong shape
        var response = await _cookie.SendAsync(Write(HttpMethod.Put, "/api/v1/editor/preferences", body));

        // Then it is a flat 400 with the problems, and the stored value is still the default
        await AssertFlat(response, HttpStatusCode.BadRequest, "invalid_request");
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["errors"]!.AsArray().Should().NotBeEmpty();
        JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!["updatedAt"].Should().BeNull();
    }

    [Fact]
    public async Task Preferences_refuse_too_many_entries_and_an_oversized_layout_and_body()
    {
        // Given 201 keymap entries, an 8 KiB+ layout and a body over 512 KiB
        var keymap = new JsonObject();
        for (var i = 0; i <= 200; i++)
        {
            keymap["a" + i] = "x";
        }

        var tooMany = new JsonObject { ["keymap"] = keymap, ["layouts"] = new JsonArray() }.ToJsonString();
        var bigLayout = new JsonObject
        {
            ["keymap"] = new JsonObject(),
            ["layouts"] = new JsonArray(new JsonObject { ["name"] = "L", ["pad"] = new string('p', 8 * 1024) }),
        }.ToJsonString();
        var bigBody = "{\"keymap\":{},\"layouts\":[],\"pad\":\"" + new string('p', 512 * 1024) + "\"}";

        // When saving each
        var many = await _cookie.SendAsync(Write(HttpMethod.Put, "/api/v1/editor/preferences", tooMany));
        var layout = await _cookie.SendAsync(Write(HttpMethod.Put, "/api/v1/editor/preferences", bigLayout));
        var body = await _cookie.SendAsync(Write(HttpMethod.Put, "/api/v1/editor/preferences", bigBody));

        // Then the first two are 400 and the last is 413, flat, and nothing is stored
        await AssertFlat(many, HttpStatusCode.BadRequest, "invalid_request");
        await AssertFlat(layout, HttpStatusCode.BadRequest, "invalid_request");
        await AssertFlat(body, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!["updatedAt"].Should().BeNull();
    }

    [Fact]
    public async Task The_bearer_opens_no_editor_route_and_the_cookie_opens_no_public_route()
    {
        // Given every served editor and public route
        var editorReads = new[] { Edit, $"{Edit}/{Guid.NewGuid()}", $"{Edit}/{Guid.NewGuid()}/history", $"{Edit}/{Guid.NewGuid()}/versions", "/api/v1/editor/preferences" };
        var publicReads = new[] { Public, $"{Public}/{Guid.NewGuid()}" };

        // When the bearer reads the editor family and the cookie reads the public family
        foreach (var path in editorReads)
        {
            await AssertFlat(await _bearer.GetAsync(path), HttpStatusCode.Unauthorized, "unauthorized");
        }

        foreach (var path in publicReads)
        {
            (await _cookie.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // And the bearer writes to the editor family and the cookie writes to the public one
        var bearerPatch = new HttpRequestMessage(HttpMethod.Patch, $"{Edit}/{Guid.NewGuid()}") { Content = Json("{}") };
        bearerPatch.Headers.Add("Origin", _server.Handshake.Url);
        var cookiePatch = Write(HttpMethod.Patch, $"{Public}/{Guid.NewGuid()}", "{}");

        // Then both are 401
        (await _bearer.SendAsync(bearerPatch)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _cookie.SendAsync(cookiePatch)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_cookie_write_without_the_same_origin_proof_is_refused_and_writes_nothing()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var body = Body(1, WithMarker(document), "[]").ToJsonString();

        // When writing with a foreign origin, with no proof, and with a wrong content type
        var foreign = Write(HttpMethod.Patch, $"{Edit}/{id}", body, origin: "http://127.0.0.1:1");
        var none = Write(HttpMethod.Patch, $"{Edit}/{id}", body, origin: null);
        var plain = Write(HttpMethod.Patch, $"{Edit}/{id}", body);
        plain.Content = new StringContent(body, Encoding.UTF8, "text/plain");
        var prefs = Write(HttpMethod.Put, "/api/v1/editor/preferences", "{\"keymap\":{},\"layouts\":[]}", origin: "http://evil.example");

        // Then each is 403 forbidden_origin and the timeline and preferences are untouched
        foreach (var request in new[] { foreign, none, plain, prefs })
        {
            await AssertFlat(await _cookie.SendAsync(request), HttpStatusCode.Forbidden, "forbidden_origin");
        }

        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
        JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!["updatedAt"].Should().BeNull();
    }

    [Fact]
    public async Task Sec_Fetch_Site_same_origin_is_accepted_as_the_proof()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var request = Write(HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(document), "[]").ToJsonString(), origin: null);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");

        // When writing with that header and no Origin
        var response = await _cookie.SendAsync(request);

        // Then it is saved
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Editor_routes_not_served_here_answer_not_available_locally()
    {
        // When calling operations that arrive in a later step
        var create = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Edit}/{Guid.NewGuid()}/comments", "{}"));
        var remove = await _cookie.SendAsync(Write(HttpMethod.Delete, $"{Edit}/{Guid.NewGuid()}/comments/{Guid.NewGuid()}", "{}"));
        var revision = await _cookie.GetAsync($"{Edit}/{Guid.NewGuid()}/proposals/availability");

        // Then each is the flat not_available_locally 404
        foreach (var response in new[] { create, remove, revision })
        {
            await AssertFlat(response, HttpStatusCode.NotFound, "not_available_locally");
        }
    }

    [Fact]
    public void Editor_routes_are_the_ones_the_contract_lists_for_this_step()
    {
        // Then the editor surface is exactly the routes served
        TimelineRoutes.EditorMapped.Should().BeEquivalentTo(new (string, string)[]
        {
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}"),
            ("PATCH", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/history"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/versions"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/render"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/renders"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/render/estimate"),
            ("GET", "/api/v1/editor/preferences"),
            ("PUT", "/api/v1/editor/preferences"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/import"),
            ("DELETE", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/duplicate"),
            ("PUT", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/name"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/restore"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/revisions/{revision}"),
            ("POST", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/versions"),
            ("PUT", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/versions/{revision}/name"),
            ("DELETE", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/versions/{revision}/name"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/export-scope"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/export"),
            ("GET", "/api/v1/projects/{projectId:guid}/edit-timelines/{timelineId}/handoff"),
        });
    }

    [Fact]
    public async Task Patch_with_a_staged_set_and_no_changeSetSeen_is_400_CHANGE_SET_SEEN_REQUIRED_and_writes_nothing()
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var body = Body(1, WithMarker(await DocumentAsync(id)), "[]", set);
        body.Remove("changeSetSeen");

        // When saving without saying how much was seen
        var response = await PatchAsync(id, body);

        // Then it is the hosted code, nothing is written and the set is untouched
        await AssertFlat(response, HttpStatusCode.BadRequest, "CHANGE_SET_SEEN_REQUIRED");
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
        Rows.Ops(id).Should().BeEmpty();
        Sets.Find(id, set)!.Status.Should().Be("pending");
    }

    [Fact]
    public async Task Patch_with_seen_zero_saves_closes_the_set_with_no_actions_and_carries_every_action_to_the_new_revision()
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var original = JsonNode.Parse(Sets.Find(id, set)!.OpsJson)!.AsArray();
        var before = DateTimeOffset.UtcNow;

        // When saving having seen none of it
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 0));

        // Then the set closes empty and its actions wait on revision 2
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(2);
        var closed = Sets.Find(id, set)!;
        closed.Status.Should().Be("accepted");
        closed.OpsJson.Should().Be("[]");
        closed.UndoJson.Should().Be("[]");
        var carried = Sets.Pending(id).Should().ContainSingle().Subject;
        carried.Id.Should().NotBe(set);
        carried.BaseRevision.Should().Be(2);
        carried.Author.Should().Be(closed.Author);
        carried.ExpiresAt.Should().Be(carried.CreatedAt + ChangeSetStore.PendingFor);
        carried.CreatedAt.Should().BeOnOrAfter(before);
        var carriedOps = JsonNode.Parse(carried.OpsJson)!.AsArray();
        carriedOps.Should().HaveCount(3);
        for (var i = 0; i < 3; i++)
        {
            JsonNode.DeepEquals(carriedOps[i], original[i]).Should().BeTrue();
        }

        JsonNode.Parse(carried.UndoJson)!.AsArray().Should().NotBeEmpty();
    }

    [Fact]
    public async Task After_a_seen_zero_save_the_carried_set_is_accepted_on_the_new_base_and_then_a_restage_works()
    {
        // Given a seen-zero save of a three-action set
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        (await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 0))).StatusCode.Should().Be(HttpStatusCode.OK);
        var carried = Sets.Pending(id).Should().ContainSingle().Subject;

        // When staging again while the carried set pends
        var refused = await StageRawAsync(id, 2, 1);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>().Should().Be("CHANGE_SET_HAS_OPS");

        // And accepting the carried set on revision 2
        var accepted = Sets.Accept(id, carried.Id, 2, 3, "api");

        // Then it lands as revision 3 and a restage on revision 3 works
        accepted.Ok.Should().BeTrue();
        accepted.Revision.Should().Be(3);
        accepted.Count.Should().Be(3);
        Sets.Find(id, carried.Id)!.Status.Should().Be("accepted");
        await StageManyAsync(id, 3, 1);
        Sets.Pending(id).Should().ContainSingle();
    }

    [Fact]
    public async Task A_seen_zero_save_whose_actions_no_longer_apply_closes_the_set_and_keeps_nothing()
    {
        // Given a set whose first marker the saved document has
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var original = JsonNode.Parse(Sets.Find(id, set)!.OpsJson)!.AsArray();
        var document = await DocumentAsync(id);
        document["markers"] = new JsonArray(original[0]!["marker"]!.DeepClone());

        // When saving that document having seen none of the set
        var response = await PatchAsync(id, WithSeen(Body(1, document, "[]", set), 0));

        // Then the save lands with the document committed, the set is closed and no remainder is kept
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(2);
        Sets.Find(id, set)!.Status.Should().Be("accepted");
        Sets.Pending(id).Should().BeEmpty();
    }

    [Fact]
    public async Task The_accept_runs_inside_the_commit_transaction_so_a_failing_commit_leaves_the_set_pending()
    {
        // Given a pending set and a database refusing the ops log
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        Exec("CREATE TRIGGER refuse_log BEFORE INSERT ON timeline_ops BEGIN SELECT RAISE(ABORT, 'refused'); END");

        // When saving with that set and having seen all of it
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 3));

        // Then nothing is committed and the set is still pending
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
        Sets.Find(id, set)!.Status.Should().Be("pending");
        Sets.Pending(id).Should().ContainSingle().Which.Id.Should().Be(set);
    }

    [Fact]
    public async Task A_failing_accept_leaves_the_document_uncommitted()
    {
        // Given a pending set and a database refusing the accept
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var before = Rows.Find(Guid.Parse(_projectId), id)!.DocumentJson;
        Exec("CREATE TRIGGER refuse_accept BEFORE UPDATE ON change_sets WHEN NEW.status = 'accepted' BEGIN SELECT RAISE(ABORT, 'refused'); END");

        // When saving with that set and having seen all of it
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 3));

        // Then the document, revision and ops log are as before
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var row = Rows.Find(Guid.Parse(_projectId), id)!;
        row.Revision.Should().Be(1);
        row.DocumentJson.Should().Be(before);
        Rows.Ops(id).Should().BeEmpty();
        Sets.Find(id, set)!.Status.Should().Be("pending");
    }

    private void Exec(string sql)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private Task<HttpResponseMessage> StageRawAsync(Guid timeline, int baseRevision, int count)
    {
        var ops = new JsonArray([.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
        {
            ["type"] = "addMarker",
            ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 200 + i, ["name"] = "Late" + i },
        })]);
        return _bearer.PostAsync($"{Public}/{timeline}/ops", Json(new JsonObject { ["baseRevision"] = baseRevision, ["ops"] = ops }.ToJsonString()));
    }

    [Fact]
    public async Task Patch_with_a_partial_seen_accepts_only_the_seen_prefix_and_keeps_the_rest_as_a_new_pending_set()
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var original = JsonNode.Parse(Sets.Find(id, set)!.OpsJson)!.AsArray();

        // When saving having seen the first one
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 1));

        // Then the set is accepted with its first action and the other two wait as a new set against revision 2
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var accepted = Sets.Find(id, set)!;
        accepted.Status.Should().Be("accepted");
        JsonNode.Parse(accepted.OpsJson)!.AsArray().Should().HaveCount(1);
        JsonNode.DeepEquals(JsonNode.Parse(accepted.OpsJson)![0], original[0]).Should().BeTrue();
        var rest = Sets.Pending(id).Should().ContainSingle().Subject;
        rest.Id.Should().NotBe(set);
        rest.BaseRevision.Should().Be(2);
        rest.Author.Should().Be(accepted.Author);
        var remaining = JsonNode.Parse(rest.OpsJson)!.AsArray();
        remaining.Should().HaveCount(2);
        JsonNode.DeepEquals(remaining[0], original[1]).Should().BeTrue();
        JsonNode.DeepEquals(remaining[1], original[2]).Should().BeTrue();
    }

    [Fact]
    public async Task Patch_with_every_action_seen_accepts_the_whole_set_and_keeps_nothing()
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);

        // When saving having seen all three
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), 3));

        // Then the set is accepted whole and nothing is pending
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(Sets.Find(id, set)!.OpsJson)!.AsArray().Should().HaveCount(3);
        Sets.Find(id, set)!.Status.Should().Be("accepted");
        Sets.Pending(id).Should().BeEmpty();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(-1)]
    public async Task Patch_with_seen_above_the_set_or_negative_is_a_flat_400_and_writes_nothing(int seen)
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);

        // When saving with that count
        var response = await PatchAsync(id, WithSeen(Body(1, WithMarker(await DocumentAsync(id)), "[]", set), seen));

        // Then it is invalid_request, nothing is written and the set is pending
        await AssertFlat(response, HttpStatusCode.BadRequest, "invalid_request");
        Rows.Find(Guid.Parse(_projectId), id)!.Revision.Should().Be(1);
        Sets.Find(id, set)!.Status.Should().Be("pending");
    }

    [Fact]
    public async Task Another_timelines_set_never_needs_seen_and_is_never_touched()
    {
        // Given a pending set of another timeline
        var id = await CreateAsync("Cut");
        var other = await CreateAsync("Other");
        var foreign = await StageManyAsync(other, 1, 2);
        var body = Body(1, WithMarker(await DocumentAsync(id)), "[]", foreign);
        body.Remove("changeSetSeen");

        // When saving this timeline with it and no seen
        var response = await PatchAsync(id, body);

        // Then it saves and the other set is pending and whole
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Sets.Find(other, foreign)!.Status.Should().Be("pending");
        Sets.Pending(other).Should().ContainSingle();
    }

    [Fact]
    public async Task A_commit_that_does_not_land_leaves_the_set_untouched_and_creates_no_remainder()
    {
        // Given a pending set of three actions and a commit made from a revision the timeline has left
        var id = await CreateAsync("Cut");
        var set = await StageManyAsync(id, 1, 3);
        var timeline = Rows.Find(Guid.Parse(_projectId), id)!;
        var accept = Sets.AcceptWithCommit(id, set, 1, 1, "api", DateTimeOffset.UtcNow, timeline.DocumentJson, timeline.DocumentJson);

        // When committing against revision 5
        var commit = Rows.Commit(id, 5, timeline.DocumentJson, "[]", "api", false, DateTimeOffset.UtcNow, accept);

        // Then it conflicts and the set is pending with its three actions and nothing else exists
        commit.Status.Should().Be(TimelineCommitStatus.Conflict);
        Sets.Find(id, set)!.Status.Should().Be("pending");
        Sets.Pending(id).Should().ContainSingle();
        JsonNode.Parse(Sets.Find(id, set)!.OpsJson)!.AsArray().Should().HaveCount(3);
    }

    [Fact]
    public async Task The_accept_callback_never_decides_a_set_of_another_timeline()
    {
        // Given a pending set of timeline B and a commit on timeline A that names it
        var id = await CreateAsync("Cut");
        var other = await CreateAsync("Other");
        var foreign = await StageManyAsync(other, 1, 2);
        var timeline = Rows.Find(Guid.Parse(_projectId), id)!;
        var accept = Sets.AcceptWithCommit(id, foreign, 1, 2, "api", DateTimeOffset.UtcNow, timeline.DocumentJson, timeline.DocumentJson);

        // When committing A
        var commit = Rows.Commit(id, 1, timeline.DocumentJson, "[]", "api", false, DateTimeOffset.UtcNow, accept);

        // Then A advanced and B's set is untouched
        commit.Status.Should().Be(TimelineCommitStatus.Committed);
        Sets.Find(other, foreign)!.Status.Should().Be("pending");
    }

    [Theory]
    [InlineData("?before=-5")]
    [InlineData("?before=0")]
    public async Task History_with_a_zero_or_negative_before_is_an_empty_page_like_hosted(string query)
    {
        // Given a timeline at revision 2
        var id = await CreateAsync("Cut");
        await PatchAsync(id, Body(1, WithMarker(await DocumentAsync(id)), "[]"));

        // When asking for revisions before a non-positive number
        var response = await _cookie.GetAsync($"{Edit}/{id}/history{query}");

        // Then it is an empty page
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["entries"]!.AsArray().Should().BeEmpty();
    }

    private ChangeSetStore Sets => new(Local, Rows);

    private static JsonObject WithSeen(JsonObject body, int seen)
    {
        body["changeSetSeen"] = seen;
        return body;
    }

    private async Task<Guid> StageManyAsync(Guid timeline, int baseRevision, int count)
    {
        var ops = new JsonArray([.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
        {
            ["type"] = "addMarker",
            ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 10 + i, ["name"] = "Beat" + i },
        })]);
        var response = await _bearer.PostAsync(
            $"/api/public/v1/projects/{_projectId}/timelines/{timeline}/ops",
            Json(new JsonObject { ["baseRevision"] = baseRevision, ["ops"] = ops }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["changeSetId"]!.GetValue<string>());
    }

    private async Task<Guid> CreateAsync(string name)
    {
        var response = await _bearer.PostAsync(Public, Json(new JsonObject { ["name"] = name }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["id"]!.GetValue<string>());
    }

    private async Task<JsonObject> DocumentAsync(Guid id) =>
        JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}"))!["document"]!.AsObject();

    private async Task<Guid> StageAsync(Guid timeline, int baseRevision)
    {
        var op = new JsonObject { ["type"] = "addMarker", ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 10, ["name"] = "Beat" } };
        var response = await _bearer.PostAsync(
            $"/api/public/v1/projects/{_projectId}/timelines/{timeline}/ops",
            Json(new JsonObject { ["baseRevision"] = baseRevision, ["ops"] = new JsonArray(op) }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["changeSetId"]!.GetValue<string>());
    }

    private Task<HttpResponseMessage> PatchAsync(Guid id, JsonObject body) =>
        _cookie.SendAsync(Write(HttpMethod.Patch, $"{Edit}/{id}", body.ToJsonString()));

    private static JsonObject Body(int baseRevision, JsonObject document, string ops, Guid? changeSetId = null)
    {
        var body = new JsonObject
        {
            ["baseRevision"] = baseRevision,
            ["ops"] = JsonNode.Parse(ops),
            ["document"] = document.DeepClone(),
        };
        if (changeSetId is { } set)
        {
            body["changeSetId"] = set.ToString("D");
            body["changeSetSeen"] = 1;
        }

        return body;
    }

    private static JsonObject WithMarker(JsonObject document)
    {
        var copy = document.DeepClone().AsObject();
        copy["markers"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 5, ["name"] = "Mark" });
        return copy;
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body, string? origin = "self")
    {
        var request = new HttpRequestMessage(method, path) { Content = Json(body) };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin == "self" ? _server.Handshake.Url : origin);
        }

        return request;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private void SetUpdated(Guid id, string updatedAt)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE timelines SET updated_at = $at WHERE id = $id";
        command.Parameters.AddWithValue("$at", updatedAt);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }

    private void Delete(Guid id, DateTimeOffset at)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE timelines SET deleted_at = $at WHERE id = $id";
        command.Parameters.AddWithValue("$at", at.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }

    private static async Task AssertFlat(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.Should().Be(status);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body.ContainsKey("error").Should().BeFalse();
        body["code"]!.GetValue<string>().Should().Be(code);
        body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
    }

    private static void AssertShape(JsonNode body, JsonNode fixture, string[]? optional = null, string[]? opaque = null, string[]? nullable = null)
    {
        optional ??= [];
        opaque ??= [];
        nullable ??= [];
        body.GetValueKind().Should().Be(fixture.GetValueKind());
        if (body is not JsonObject bodyObject || fixture is not JsonObject fixtureObject)
        {
            return;
        }

        foreach (var key in fixtureObject.Select(p => p.Key).Where(key => !optional.Contains(key)))
        {
            bodyObject.ContainsKey(key).Should().BeTrue($"the fixture key '{key}' must be answered");
        }

        foreach (var (key, value) in bodyObject)
        {
            (fixtureObject.ContainsKey(key) || optional.Contains(key)).Should().BeTrue($"the answer key '{key}' is not in the fixture");
            if (!fixtureObject.ContainsKey(key) || opaque.Contains(key))
            {
                continue;
            }

            var expected = fixtureObject[key];
            if (value is null || expected is null)
            {
                (value is null && expected is null || nullable.Contains(key) || value is not null && expected is null && key == "seedStepResultId").Should().BeTrue($"'{key}' null-ness must match the fixture");
                continue;
            }

            if (value is JsonArray array && expected is JsonArray expectedArray)
            {
                if (array.Count > 0 && expectedArray.Count > 0)
                {
                    AssertShape(array[0]!, expectedArray[0]!, optional, opaque, nullable);
                }

                continue;
            }

            AssertShape(value, expected, optional, opaque, nullable);
        }
    }

    private static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "design", "local-editor-contract.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
