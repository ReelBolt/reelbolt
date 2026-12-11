using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class EditorManageServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string CapMessage = "This timeline already has 100 named versions. Remove a name to add another.";
    private const string NameTooLong = "The name can be at most 200 characters long.";
    private const string NameRequired = "Give the version a name (1 to 80 characters).";
    private static readonly JsonSerializerOptions HostedJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-mg-" + Guid.NewGuid().ToString("N"));
    private string _root = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _bearer = null!;
    private HttpClient _cookie = null!;
    private string _projectId = null!;
    private string _otherProjectId = null!;

    private string Edit => $"/api/v1/projects/{_projectId}/edit-timelines";

    private string Public => $"/api/public/v1/projects/{_projectId}/timelines";

    private Guid Project => Guid.Parse(_projectId);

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
    public async Task Create_answers_201_with_the_hosted_post_keys_a_blank_document_and_a_milestone_snapshot()
    {
        // Given nothing
        // When creating with a padded name
        var response = await Send(HttpMethod.Post, Edit, "{\"name\":\"  Cut  \"}");

        // Then it is the hosted POST shape at revision 1
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Body(response);
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditTimelineResponse(Guid.NewGuid(), Guid.NewGuid(), "n", 1, null!, null, At, At, UnplacedItems: [])));
        body["name"]!.GetValue<string>().Should().Be("Cut");
        body["revision"]!.GetValue<int>().Should().Be(1);
        body["projectId"]!.GetValue<string>().Should().Be(_projectId);
        body["seedStepResultId"].Should().BeNull();
        body["unplacedItems"]!.AsArray().Should().BeEmpty();
        body["document"]!["name"]!.GetValue<string>().Should().Be("Cut");
        body["document"]!["id"]!.GetValue<string>().Should().Be(body["id"]!.GetValue<string>());
        var id = Guid.Parse(body["id"]!.GetValue<string>());
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
        JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray().Select(n => n!["id"]!.GetValue<string>()).Should().Contain(id.ToString("D"));
    }

    [Fact]
    public async Task Create_with_chosen_settings_keeps_them_and_a_bad_format_is_a_flat_400()
    {
        // Given a 1280x720 request and a 4x4 request
        var good = await Send(HttpMethod.Post, Edit, SettingsBody("Wide", 1280, 720));
        var bad = await Send(HttpMethod.Post, Edit, SettingsBody("Tiny", 4, 4));

        // Then the first keeps its size
        good.StatusCode.Should().Be(HttpStatusCode.Created);
        var settings = (await Body(good))["document"]!["settings"]!;
        settings["width"]!.GetValue<int>().Should().Be(1280);
        settings["height"]!.GetValue<int>().Should().Be(720);

        // And the second is refused with the hosted prefix
        var refused = await Flat(bad, HttpStatusCode.BadRequest, "invalid_request");
        refused["message"]!.GetValue<string>().Should().StartWith("The chosen format is not supported: ");
        Rows.List(Project).Select(t => t.Name).Should().Equal("Wide");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":\"   \"}")]
    public async Task Create_without_a_name_is_a_flat_400_and_writes_nothing(string body)
    {
        // Given a body with no usable name
        // When creating
        var response = await Send(HttpMethod.Post, Edit, body);

        // Then the hosted sentence answers and nothing exists
        var refused = await Flat(response, HttpStatusCode.BadRequest, "invalid_request");
        refused["message"]!.GetValue<string>().Should().Be("name must not be null or whitespace-only");
        Rows.List(Project).Should().BeEmpty();
    }

    [Fact]
    public async Task Create_refuses_a_control_character_a_name_over_200_and_a_seed()
    {
        // Given three bad bodies
        var control = await Send(HttpMethod.Post, Edit, "{\"name\":\"a\\nb\"}");
        var tooLong = await Send(HttpMethod.Post, Edit, "{\"name\":\"" + new string('x', 201) + "\"}");
        var seeded = await Send(HttpMethod.Post, Edit, "{\"name\":\"ok\",\"seedStepResultId\":\"" + Guid.NewGuid() + "\"}");

        // Then the hosted messages and codes answer
        (await Flat(control, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(TimelineLimits.NameHasControlCharacterMessage);
        (await Flat(tooLong, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(NameTooLong);
        await Flat(seeded, HttpStatusCode.NotFound, "not_found");
        Rows.List(Project).Should().BeEmpty();
    }

    [Fact]
    public async Task Create_in_an_unknown_project_is_a_flat_404()
    {
        // Given an unknown project
        // When creating in it
        var response = await Send(HttpMethod.Post, $"/api/v1/projects/{Guid.NewGuid()}/edit-timelines", "{\"name\":\"x\"}");

        // Then it is a flat not_found
        await Flat(response, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Duplicate_copies_the_current_document_at_revision_one_with_a_duplicate_snapshot()
    {
        // Given a timeline at revision 2 with a marker
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When duplicating without a name
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{}");

        // Then it is the hosted 201 with a fresh id in the document
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Body(response);
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditTimelineResponse(Guid.NewGuid(), Guid.NewGuid(), "n", 1, null!, null, At, At)));
        body["name"]!.GetValue<string>().Should().Be("Cut (copy)");
        body["revision"]!.GetValue<int>().Should().Be(1);
        var copy = Guid.Parse(body["id"]!.GetValue<string>());
        copy.Should().NotBe(id);
        body["document"]!["id"]!.GetValue<string>().Should().Be(copy.ToString("D"));
        body["document"]!["name"]!.GetValue<string>().Should().Be("Cut (copy)");
        body["document"]!["markers"]!.AsArray().Should().ContainSingle();
        Rows.Snapshots(copy).Should().ContainSingle().Which.Should().Be((1, "duplicate", (string?)null));
        Rows.Find(Project, id)!.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Duplicate_trims_a_given_name_shortens_the_default_and_refuses_bad_names()
    {
        // Given a timeline whose name is 200 characters
        var id = await CreateAsync(new string('n', 200));

        // When duplicating with four different bodies
        var named = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{\"name\":\"  Take 2  \"}");
        var shortened = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{\"name\":\" \"}");
        var control = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{\"name\":\"a\\tb\"}");
        var tooLong = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{\"name\":\"" + new string('x', 201) + "\"}");

        // Then the names and refusals follow the hosted rules
        (await Body(named))["name"]!.GetValue<string>().Should().Be("Take 2");
        (await Body(shortened))["name"]!.GetValue<string>().Should().Be(new string('n', 193) + " (copy)");
        (await Flat(control, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(TimelineLimits.NameHasControlCharacterMessage);
        (await Flat(tooLong, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(NameTooLong);
        Rows.List(Project).Should().HaveCount(3);
    }

    [Fact]
    public async Task Duplicate_of_an_unknown_or_deleted_timeline_is_404()
    {
        // Given a deleted timeline
        var id = await CreateAsync("Gone");
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // When duplicating it and an unknown one
        var deleted = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{}");
        var unknown = await Send(HttpMethod.Post, $"{Edit}/{Guid.NewGuid()}/duplicate", "{}");

        // Then both are flat 404 and nothing was created
        await Flat(deleted, HttpStatusCode.NotFound, "not_found");
        await Flat(unknown, HttpStatusCode.NotFound, "not_found");
        Rows.List(Project).Should().BeEmpty();
    }

    [Fact]
    public async Task Rename_changes_the_name_in_row_and_document_but_not_the_revision_or_ops_log()
    {
        // Given a timeline at revision 2
        var id = await CreateAsync("Old");
        (await Patch(id, 1, await DocumentAsync(id))).StatusCode.Should().Be(HttpStatusCode.OK);
        var opsBefore = Rows.Ops(id).Count;

        // When renaming it with surrounding spaces
        var response = await Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"  New  \"}");

        // Then the answer is the hosted shape at revision 2
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Body(response);
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditTimelineResponse(Guid.NewGuid(), Guid.NewGuid(), "n", 1, null!, null, At, At)));
        body["name"]!.GetValue<string>().Should().Be("New");
        body["revision"]!.GetValue<int>().Should().Be(2);
        body["document"]!["name"]!.GetValue<string>().Should().Be("New");
        Rows.Find(Project, id)!.Name.Should().Be("New");
        Rows.Ops(id).Should().HaveCount(opsBefore);

        // And a save from the same base still applies
        (await Patch(id, 2, body["document"]!.AsObject())).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("{\"name\":\"   \"}", 0)]
    [InlineData("{\"name\":\"CHARS201\"}", 201)]
    public async Task Rename_to_an_empty_or_overlong_name_is_a_violation_array_and_writes_nothing(string body, int length)
    {
        // Given a timeline
        var id = await CreateAsync("Old");
        var payload = body.Replace("CHARS201", new string('x', 201), StringComparison.Ordinal);

        // When renaming it
        var response = await Send(HttpMethod.Put, $"{Edit}/{id}/name", payload);

        // Then a 400 array quotes the length found
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violation = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Should().ContainSingle().Subject!.AsObject();
        violation["path"]!.GetValue<string>().Should().Be("name");
        violation["message"]!.GetValue<string>().Should().Be($"name must be 1 to 200 characters after trimming, found {length}");
        Rows.Find(Project, id)!.Name.Should().Be("Old");
    }

    [Fact]
    public async Task Rename_with_a_control_character_is_a_violation_and_an_unknown_timeline_is_404()
    {
        // Given a timeline
        var id = await CreateAsync("Old");

        // When renaming with a line break and renaming an unknown one
        var control = await Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"a\\nb\"}");
        var unknown = await Send(HttpMethod.Put, $"{Edit}/{Guid.NewGuid()}/name", "{\"name\":\"ok\"}");

        // Then the violation has the hosted sentence
        control.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violation = JsonNode.Parse(await control.Content.ReadAsStringAsync())!.AsArray().Should().ContainSingle().Subject!.AsObject();
        violation["path"]!.GetValue<string>().Should().Be("name");
        violation["message"]!.GetValue<string>().Should().Be(TimelineLimits.NameHasControlCharacterMessage);
        await Flat(unknown, HttpStatusCode.NotFound, "not_found");
        Rows.Find(Project, id)!.Name.Should().Be("Old");
    }

    [Fact]
    public async Task Delete_is_204_advances_the_revision_hides_the_timeline_and_fills_the_trash()
    {
        // Given a timeline at revision 1
        var id = await CreateAsync("Cut");
        var before = DateTimeOffset.UtcNow;

        // When deleting it
        var response = await Send(HttpMethod.Delete, $"{Edit}/{id}");

        // Then it is 204 with no body
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();

        // And every read of it is 404 and the list is empty
        (await _cookie.GetAsync($"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _cookie.GetAsync($"{Edit}/{id}/history")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _cookie.GetAsync($"{Edit}/{id}/versions")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray().Should().BeEmpty();

        // And the trash holds it at revision 2 with a 30 day purge date
        var trash = JsonNode.Parse(await _cookie.GetStringAsync(Edit + "?state=deleted"))!.AsArray().Should().ContainSingle().Subject!.AsObject();
        trash["id"]!.GetValue<string>().Should().Be(id.ToString("D"));
        trash["revision"]!.GetValue<int>().Should().Be(2);
        var deletedAt = trash["deletedAt"]!.GetValue<DateTime>();
        deletedAt.Should().BeOnOrAfter(before.UtcDateTime);
        trash["purgesAt"]!.GetValue<DateTime>().Should().Be(deletedAt + TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Delete_twice_or_unknown_is_404_and_a_patch_after_a_delete_is_404()
    {
        // Given a deleted timeline
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // When deleting again, deleting an unknown one and patching it
        var again = await Send(HttpMethod.Delete, $"{Edit}/{id}");
        var unknown = await Send(HttpMethod.Delete, $"{Edit}/{Guid.NewGuid()}");
        var patched = await Patch(id, 1, document);

        // Then all are flat 404 and the trash row is at revision 2
        await Flat(again, HttpStatusCode.NotFound, "not_found");
        await Flat(unknown, HttpStatusCode.NotFound, "not_found");
        await Flat(patched, HttpStatusCode.NotFound, "not_found");
        Rows.ListDeleted(Project, DateTimeOffset.UtcNow).Should().ContainSingle().Which.Revision.Should().Be(2);
    }

    [Fact]
    public async Task Restore_brings_the_same_row_back_as_the_hosted_summary_and_empties_the_trash()
    {
        // Given a deleted timeline
        var id = await CreateAsync("Cut");
        var created = Rows.Find(Project, id)!;
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // When restoring it
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/restore", "{}");

        // Then the summary has no deletedAt or purgesAt
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Body(response);
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditTimelineSummaryResponse(Guid.NewGuid(), "n", 1, null, At, At)));
        body["id"]!.GetValue<string>().Should().Be(id.ToString("D"));
        body["name"]!.GetValue<string>().Should().Be("Cut");
        body["revision"]!.GetValue<int>().Should().Be(2);
        body["createdAt"]!.GetValue<DateTime>().Should().Be(created.CreatedAt.UtcDateTime);

        // And the row is the same one, live again
        Rows.Find(Project, id)!.DocumentJson.Should().Be(created.DocumentJson);
        Rows.ListDeleted(Project, DateTimeOffset.UtcNow).Should().BeEmpty();
        JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Restore_is_404_unless_deleted_inside_the_thirty_day_window()
    {
        // Given live, 31 days deleted and 29 days deleted timelines
        var live = await CreateAsync("Live");
        var expired = await CreateAsync("Expired");
        var inside = await CreateAsync("Inside");
        SetDeleted(expired, DateTimeOffset.UtcNow.AddDays(-31));
        SetDeleted(inside, DateTimeOffset.UtcNow.AddDays(-29));

        // When restoring each and an unknown id
        var liveAnswer = await Send(HttpMethod.Post, $"{Edit}/{live}/restore", "{}");
        var expiredAnswer = await Send(HttpMethod.Post, $"{Edit}/{expired}/restore", "{}");
        var insideAnswer = await Send(HttpMethod.Post, $"{Edit}/{inside}/restore", "{}");
        var unknownAnswer = await Send(HttpMethod.Post, $"{Edit}/{Guid.NewGuid()}/restore", "{}");

        // Then only the one inside the window restores
        await Flat(liveAnswer, HttpStatusCode.NotFound, "not_found");
        await Flat(expiredAnswer, HttpStatusCode.NotFound, "not_found");
        insideAnswer.StatusCode.Should().Be(HttpStatusCode.OK);
        await Flat(unknownAnswer, HttpStatusCode.NotFound, "not_found");
        Rows.Find(Project, expired).Should().BeNull();
        Rows.Find(Project, inside).Should().NotBeNull();
    }

    [Fact]
    public async Task Revisions_answer_current_snapshot_and_the_hosted_unavailable_body()
    {
        // Given revision 3 with a snapshot at 1 and none at 2
        var id = await CreateAsync("Cut");
        var first = await DocumentAsync(id);
        (await Patch(id, 1, WithMarker(first))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Patch(id, 2, WithMarker(first))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When reading revisions 3, 1, 2, 0 and 9
        var current = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/3");
        var snapshot = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/1");
        var missing = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/2");
        var zero = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/0");
        var future = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/9");

        // Then current carries the live document
        var keys = HostedKeys(new EditTimelineRevisionResponse(Guid.NewGuid(), 1, "current", null!));
        var currentBody = await Body(current);
        Keys(currentBody).Should().BeEquivalentTo(keys);
        currentBody["source"]!.GetValue<string>().Should().Be("current");
        currentBody["revision"]!.GetValue<int>().Should().Be(3);
        currentBody["id"]!.GetValue<string>().Should().Be(id.ToString("D"));
        JsonNode.DeepEquals(currentBody["document"], JsonNode.Parse(Rows.Find(Project, id)!.DocumentJson)).Should().BeTrue();

        // And the snapshot carries the stored document
        var snapshotBody = await Body(snapshot);
        Keys(snapshotBody).Should().BeEquivalentTo(keys);
        snapshotBody["source"]!.GetValue<string>().Should().Be("snapshot");
        snapshotBody["document"]!["markers"]!.AsArray().Should().BeEmpty();

        // And revision 2 names the restorable set
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var unavailable = await Body(missing);
        Keys(unavailable).Should().BeEquivalentTo(HostedKeys(new EditTimelineRevisionUnavailableResponse("m", 2, [1])));
        unavailable["requestedRevision"]!.GetValue<int>().Should().Be(2);
        unavailable["restorableRevisions"]!.AsArray().Select(r => r!.GetValue<int>()).Should().Equal(1, 3);
        unavailable["message"]!.GetValue<string>().Should().Contain("revision 2");

        // And outside 1..current is a plain flat 404
        await Flat(zero, HttpStatusCode.NotFound, "not_found");
        await Flat(future, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Revisions_of_a_deleted_or_unknown_timeline_is_404()
    {
        // Given a deleted timeline
        var id = await CreateAsync("Gone");
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // When reading a revision of it and of an unknown one
        var deleted = await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/1");
        var unknown = await Send(HttpMethod.Get, $"{Edit}/{Guid.NewGuid()}/revisions/1");

        // Then both are flat 404
        await Flat(deleted, HttpStatusCode.NotFound, "not_found");
        await Flat(unknown, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task A_restore_patch_stores_the_replaced_revision_as_before_restore()
    {
        // Given revision 2 and the stored revision 1 document
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        var replaced = Rows.Find(Project, id)!.DocumentJson;
        var snapshot = (await Body(await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/1")))["document"]!.AsObject();

        // When restoring revision 1 through the restore op
        var body = new JsonObject
        {
            ["baseRevision"] = 2,
            ["ops"] = new JsonArray(new JsonObject { ["type"] = "restore", ["revision"] = 1 }),
            ["document"] = snapshot.DeepClone(),
        };
        var response = await Send(HttpMethod.Patch, $"{Edit}/{id}", body.ToJsonString());

        // Then revision 3 is live and revision 2 is kept as beforeRestore
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response))["revision"]!.GetValue<int>().Should().Be(3);
        Rows.Snapshots(id).Should().Contain((2, "beforeRestore", (string?)null));
        Rows.SnapshotDocument(id, 2).Should().Be(replaced);
        (await Body(await Send(HttpMethod.Get, $"{Edit}/{id}/revisions/2")))["source"]!.GetValue<string>().Should().Be("snapshot");
    }

    [Fact]
    public async Task Create_version_named_names_the_existing_snapshot_of_the_current_revision()
    {
        // Given a new timeline whose revision 1 has a milestone snapshot
        var id = await CreateAsync("Cut");

        // When saving a named version
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"  Rough cut  \"}");

        // Then it is 201 with the hosted keys and no second snapshot
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Body(response);
        Keys(body).Should().BeSubsetOf(HostedKeys(new EditTimelineVersionResponse(1, "n", "named", At, At, "x", "person")));
        body["revision"]!.GetValue<int>().Should().Be(1);
        body["name"]!.GetValue<string>().Should().Be("Rough cut");
        body["cause"]!.GetValue<string>().Should().Be("named");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "named", "Rough cut"));
        var versions = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/versions"))!["versions"]!.AsArray();
        versions.Should().ContainSingle().Which!["name"]!.GetValue<string>().Should().Be("Rough cut");
    }

    [Fact]
    public async Task Create_version_at_a_revision_without_a_snapshot_stores_the_current_document()
    {
        // Given revision 2 with no snapshot
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When saving a named version
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"v2\",\"cause\":\"named\"}");

        // Then revision 2 is stored with the live document
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        Rows.Snapshots(id).Should().Contain((2, "named", "v2"));
        Rows.SnapshotDocument(id, 2).Should().Be(Rows.Find(Project, id)!.DocumentJson);
    }

    [Fact]
    public async Task Create_version_before_proposal_ignores_the_name_and_reuses_the_snapshot()
    {
        // Given revision 2
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When saving a named beforeProposal checkpoint twice
        var first = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"ignored\",\"cause\":\" beforeProposal \"}");
        var second = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"cause\":\"beforeProposal\"}");

        // Then one unnamed snapshot exists and both answers are 201
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await Body(second);
        body.ContainsKey("name").Should().BeFalse();
        body["cause"]!.GetValue<string>().Should().Be("beforeProposal");
        Rows.Snapshots(id).Where(s => s.Revision == 2).Should().ContainSingle().Which.Should().Be((2, "beforeProposal", (string?)null));
    }

    [Theory]
    [InlineData("{\"name\":\"x\",\"cause\":\"auto\"}", "cause", "cause must be 'named' or 'beforeProposal'")]
    [InlineData("{}", "name", NameRequired)]
    [InlineData("{\"name\":\"   \"}", "name", NameRequired)]
    [InlineData("{\"name\":\"LONG81\"}", "name", "The name can be at most 80 characters long.")]
    [InlineData("{\"name\":\"a\\nb\"}", "name", "The name cannot contain control characters such as line breaks, tabs or invisible codes.")]
    public async Task Create_version_refusals_are_a_violation_array_and_write_nothing(string body, string path, string message)
    {
        // Given a timeline with its milestone snapshot
        var id = await CreateAsync("Cut");
        var payload = body.Replace("LONG81", new string('x', 81), StringComparison.Ordinal);

        // When saving that version
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", payload);

        // Then a 400 array carries the one violation
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violation = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Should().ContainSingle().Subject!.AsObject();
        violation["path"]!.GetValue<string>().Should().Be(path);
        violation["message"]!.GetValue<string>().Should().Be(message);
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task At_one_hundred_names_a_new_name_is_a_flat_400_but_renaming_a_named_one_is_not()
    {
        // Given revision 2 and 100 named versions elsewhere
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var revision = 1000; revision < 1100; revision++)
        {
            InsertSnapshot(id, revision, "named", "v" + revision);
        }

        // When naming two unnamed revisions and renaming a named one
        var capped = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"one more\"}");
        var cappedPut = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", "{\"name\":\"one more\"}");
        var renamed = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1000/name", "{\"name\":\"renamed\"}");

        // Then the first two carry the hosted cap sentence
        (await Flat(capped, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(CapMessage);
        (await Flat(cappedPut, HttpStatusCode.BadRequest, "invalid_request"))["message"]!.GetValue<string>().Should().Be(CapMessage);

        // And the rename works and nothing was stored at revision 2
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(renamed))["name"]!.GetValue<string>().Should().Be("renamed");
        Rows.Snapshots(id).Should().NotContain(s => s.Revision == 2);
    }

    [Fact]
    public async Task Create_version_of_an_unknown_timeline_is_404()
    {
        // Given an unknown timeline
        // When saving a version on it
        var response = await Send(HttpMethod.Post, $"{Edit}/{Guid.NewGuid()}/versions", "{\"name\":\"x\"}");

        // Then it is a flat 404
        await Flat(response, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Name_and_unname_a_version_follow_the_hosted_rules()
    {
        // Given a timeline whose revision 1 snapshot is a milestone
        var id = await CreateAsync("Cut");

        // When naming, renaming, unnaming twice and touching revision 7
        var named = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", "{\"name\":\" First \"}");
        var renamed = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", "{\"name\":\"Second\"}");
        var unnamed = await Send(HttpMethod.Delete, $"{Edit}/{id}/versions/1/name");
        var again = await Send(HttpMethod.Delete, $"{Edit}/{id}/versions/1/name");
        var missingPut = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/7/name", "{\"name\":\"x\"}");
        var missingDelete = await Send(HttpMethod.Delete, $"{Edit}/{id}/versions/7/name");

        // Then naming gives a trimmed named version
        var first = await Body(named);
        first["name"]!.GetValue<string>().Should().Be("First");
        first["cause"]!.GetValue<string>().Should().Be("named");
        (await Body(renamed))["name"]!.GetValue<string>().Should().Be("Second");

        // And unnaming makes it auto without a name, twice alike
        var cleared = await Body(unnamed);
        cleared.ContainsKey("name").Should().BeFalse();
        cleared["cause"]!.GetValue<string>().Should().Be("auto");
        var repeated = await Body(again);
        repeated.ContainsKey("name").Should().BeFalse();
        repeated["cause"]!.GetValue<string>().Should().Be("auto");

        // And a missing version is a flat 404
        await Flat(missingPut, HttpStatusCode.NotFound, "not_found");
        await Flat(missingDelete, HttpStatusCode.NotFound, "not_found");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "auto", (string?)null));
    }

    [Fact]
    public async Task Unname_of_a_milestone_that_was_never_named_leaves_it_a_milestone()
    {
        // Given a timeline whose revision 1 snapshot is a milestone
        var id = await CreateAsync("Cut");

        // When unnaming it
        var response = await Send(HttpMethod.Delete, $"{Edit}/{id}/versions/1/name");

        // Then the version is unchanged
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response))["cause"]!.GetValue<string>().Should().Be("milestone");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":\" \"}")]
    public async Task Name_a_version_without_a_name_is_a_violation_array_and_changes_nothing(string body)
    {
        // Given a timeline with its milestone snapshot
        var id = await CreateAsync("Cut");

        // When naming revision 1 without a name
        var response = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", body);

        // Then a 400 array at name answers
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var violation = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Should().ContainSingle().Subject!.AsObject();
        violation["path"]!.GetValue<string>().Should().Be("name");
        violation["message"]!.GetValue<string>().Should().Be(NameRequired);
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task Another_projects_route_never_reaches_a_timeline_it_does_not_own()
    {
        // Given a timeline and a deleted one of project trip
        var id = await CreateAsync("Mine");
        var gone = await CreateAsync("Gone");
        (await Send(HttpMethod.Delete, $"{Edit}/{gone}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var other = $"/api/v1/projects/{_otherProjectId}/edit-timelines";

        // When every route is called through project other
        var answers = new[]
        {
            await Send(HttpMethod.Delete, $"{other}/{id}"),
            await Send(HttpMethod.Post, $"{other}/{id}/duplicate", "{}"),
            await Send(HttpMethod.Put, $"{other}/{id}/name", "{\"name\":\"Stolen\"}"),
            await Send(HttpMethod.Post, $"{other}/{gone}/restore", "{}"),
            await Send(HttpMethod.Get, $"{other}/{id}/revisions/1"),
            await Send(HttpMethod.Post, $"{other}/{id}/versions", "{\"name\":\"x\"}"),
            await Send(HttpMethod.Put, $"{other}/{id}/versions/1/name", "{\"name\":\"x\"}"),
            await Send(HttpMethod.Delete, $"{other}/{id}/versions/1/name"),
        };

        // Then each is a flat 404 and nothing changed
        foreach (var answer in answers)
        {
            await Flat(answer, HttpStatusCode.NotFound, "not_found");
        }

        Rows.Find(Project, id)!.Name.Should().Be("Mine");
        Rows.Find(Project, id)!.Revision.Should().Be(1);
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
        Rows.ListDeleted(Project, DateTimeOffset.UtcNow).Should().ContainSingle();
        Rows.List(Guid.Parse(_otherProjectId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("POST", "/import")]
    [InlineData("GET", "/{id}/export-scope")]
    [InlineData("GET", "/{id}/export")]
    [InlineData("GET", "/{id}/handoff")]
    public async Task Import_and_export_are_a_flat_404_not_available_locally(string method, string suffix)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");

        // When calling an import or export route
        var path = Edit + suffix.Replace("{id}", id.ToString("D"), StringComparison.Ordinal);
        var response = await Send(new HttpMethod(method), path, method == "POST" ? "{}" : null);

        // Then it is the contract refusal without a feature
        var body = await Flat(response, HttpStatusCode.NotFound, "not_available_locally");
        body.ContainsKey("feature").Should().BeFalse();
        body["message"]!.GetValue<string>().Should().Be("This operation is not available on the local engine.");
        Rows.List(Project).Should().ContainSingle();
    }

    [Fact]
    public async Task Every_new_write_from_another_origin_is_403_and_changes_nothing()
    {
        // Given a timeline and every new write route
        var id = await CreateAsync("Cut");
        var writes = new (HttpMethod Method, string Path, string Body)[]
        {
            (HttpMethod.Post, Edit, "{\"name\":\"x\"}"),
            (HttpMethod.Post, $"{Edit}/{id}/duplicate", "{}"),
            (HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"x\"}"),
            (HttpMethod.Delete, $"{Edit}/{id}", "{}"),
            (HttpMethod.Post, $"{Edit}/{id}/restore", "{}"),
            (HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"x\"}"),
            (HttpMethod.Put, $"{Edit}/{id}/versions/1/name", "{\"name\":\"x\"}"),
            (HttpMethod.Delete, $"{Edit}/{id}/versions/1/name", "{}"),
        };

        // When each is sent with a foreign origin
        foreach (var (method, path, body) in writes)
        {
            var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("Origin", "http://evil.example");
            await Flat(await _cookie.SendAsync(request), HttpStatusCode.Forbidden, "forbidden_origin");
        }

        // Then the timeline is as created
        Rows.List(Project).Should().ContainSingle().Which.Name.Should().Be("Cut");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task The_bearer_token_alone_opens_neither_a_new_read_nor_a_new_write()
    {
        // Given a timeline and a client with only the bearer token
        var id = await CreateAsync("Cut");

        // When it reads a revision and deletes the timeline
        var read = await _bearer.GetAsync($"{Edit}/{id}/revisions/1");
        var write = await _bearer.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"{Edit}/{id}") { Content = new StringContent("{}", Encoding.UTF8, "application/json") });

        // Then both are refused and the timeline is intact
        read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        write.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Rows.Find(Project, id).Should().NotBeNull();
    }

    [Fact]
    public void The_editor_route_list_names_every_new_route()
    {
        // Given the editor routes the engine reports
        var mapped = TimelineRoutes.EditorMapped;

        // Then every later contract row is in it
        var edit = "/api/v1/projects/{projectId:guid}/edit-timelines";
        mapped.Should().Contain(
        [
            ("POST", edit),
            ("POST", edit + "/import"),
            ("DELETE", edit + "/{timelineId}"),
            ("POST", edit + "/{timelineId}/duplicate"),
            ("PUT", edit + "/{timelineId}/name"),
            ("POST", edit + "/{timelineId}/restore"),
            ("GET", edit + "/{timelineId}/revisions/{revision}"),
            ("POST", edit + "/{timelineId}/versions"),
            ("PUT", edit + "/{timelineId}/versions/{revision}/name"),
            ("DELETE", edit + "/{timelineId}/versions/{revision}/name"),
            ("GET", edit + "/{timelineId}/export-scope"),
            ("GET", edit + "/{timelineId}/export"),
            ("GET", edit + "/{timelineId}/handoff"),
        ]);
    }

    [Fact]
    public async Task A_rename_changes_the_stored_document_name_not_only_the_row()
    {
        // Given a timeline named Old
        var id = await CreateAsync("Old");

        // When renaming it
        (await Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"New\"}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Then a later read of the document carries the new name
        (await DocumentAsync(id))["name"]!.GetValue<string>().Should().Be("New");
        JsonNode.Parse(Rows.Find(Project, id)!.DocumentJson)!["name"]!.GetValue<string>().Should().Be("New");
    }

    [Fact]
    public async Task A_version_on_a_deleted_timeline_is_a_flat_404_and_writes_no_snapshot()
    {
        // Given a deleted timeline
        var id = await CreateAsync("Cut");
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // When creating a version on it
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"Late\"}");

        // Then it is a flat 404 and the only snapshot is still the first
        await Flat(response, HttpStatusCode.NotFound, "not_found");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task The_longest_timeline_name_and_version_name_are_accepted()
    {
        // Given a timeline
        var id = await CreateAsync("Cut");

        // When renaming to 200 characters and naming a version with 80
        var rename = await Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"" + new string('r', 200) + "\"}");
        var version = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", "{\"name\":\"" + new string('v', 80) + "\"}");

        // Then both are accepted
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Project, id)!.Name.Should().Be(new string('r', 200));
        version.StatusCode.Should().Be(HttpStatusCode.Created);
        (await Body(version))["name"]!.GetValue<string>().Should().Be(new string('v', 80));
    }

    [Fact]
    public async Task Restore_sets_updated_at_to_the_restore_time()
    {
        // Given a timeline deleted a minute ago
        var id = await CreateAsync("Cut");
        (await Send(HttpMethod.Delete, $"{Edit}/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var deletedAt = Rows.ListDeleted(Project, DateTimeOffset.UtcNow).Single().DeletedAt!.Value;

        // When restoring it
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/restore", "{}");

        // Then updatedAt is the restore time, later than the deletion
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(response))["updatedAt"]!.GetValue<DateTime>().Should().BeAfter(deletedAt.UtcDateTime);
    }

    [Fact]
    public async Task Restore_is_refused_exactly_thirty_days_after_the_deletion_and_allowed_one_second_before()
    {
        // Given a timeline deleted at a fixed time
        var id = await CreateAsync("Cut");
        var deletedAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        Rows.Delete(Project, id, deletedAt).Should().BeTrue();

        // When restoring at exactly 30 days and then one second earlier
        var atBoundary = Rows.Restore(Project, id, deletedAt + TimelineStore.TrashWindow);
        var before = Rows.Restore(Project, id, deletedAt + TimelineStore.TrashWindow - TimeSpan.FromSeconds(1));

        // Then the boundary is refused and the earlier one restores with updatedAt set to that time
        atBoundary.Should().BeNull();
        before.Should().NotBeNull();
        before!.UpdatedAt.Should().Be(deletedAt + TimelineStore.TrashWindow - TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("\\u3164")]
    [InlineData("\\u2800")]
    [InlineData("\\u115F\\u1160")]
    [InlineData("\\uFFA0")]
    [InlineData("\\u0301\\u0302")]
    [InlineData("\\uDB40\\uDC01\\uDB40\\uDC41")]
    [InlineData(" \\u3164 \\u200B")]
    public async Task A_name_made_only_of_invisible_or_combining_characters_is_a_400_on_every_route(string escaped)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var body = "{\"name\":\"" + escaped + "\"}";

        // When the name goes to create, duplicate, rename and both version routes
        var responses = new[]
        {
            await Send(HttpMethod.Post, Edit, body),
            await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", body),
            await Send(HttpMethod.Put, $"{Edit}/{id}/name", body),
            await Send(HttpMethod.Post, $"{Edit}/{id}/versions", body),
            await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", body),
        };

        // Then every one is a 400 and nothing changed
        responses.Select(response => response.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.BadRequest);
        Rows.List(Project).Select(t => t.Name).Should().Equal("Cut");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task A_name_with_a_visible_letter_and_a_combining_mark_is_accepted()
    {
        // Given a name of e and a combining acute accent
        var response = await Send(HttpMethod.Post, Edit, "{\"name\":\"e\\u0301\"}");

        // Then it is created
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Sixteen_parallel_creates_at_499_timelines_leave_exactly_500()
    {
        // Given a project holding 499 timelines
        Fill(TimelineLimits.MaxTimelinesPerProject - 1);

        // When sixteen creates race
        var responses = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Send(HttpMethod.Post, Edit, "{\"name\":\"race" + index + "\"}")));

        // Then exactly one is created, the others are the named refusal, and the count is 500
        responses.Count(response => response.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(response => response.StatusCode == HttpStatusCode.BadRequest).Should().Be(15);
        Rows.List(Project).Should().HaveCount(TimelineLimits.MaxTimelinesPerProject);
    }

    [Fact]
    public async Task Restore_at_the_timeline_limit_is_the_named_400_and_works_once_a_place_is_free()
    {
        // Given a deleted timeline and a project that filled up since
        var deleted = await CreateAsync("Gone");
        (await Send(HttpMethod.Delete, $"{Edit}/{deleted}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Fill(TimelineLimits.MaxTimelinesPerProject);

        // When restoring it
        var refused = await Send(HttpMethod.Post, $"{Edit}/{deleted}/restore", "{}");

        // Then it is the named refusal and it stays in the trash
        var body = await Flat(refused, HttpStatusCode.BadRequest, "timeline_limit_reached");
        body["message"]!.GetValue<string>().Should().Be(TimelineLimits.TimelineLimitMessage);
        Rows.ListDeleted(Project, DateTimeOffset.UtcNow).Should().ContainSingle();

        // And after deleting one live timeline the restore works
        (await Send(HttpMethod.Delete, $"{Edit}/{Rows.List(Project)[0].Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Send(HttpMethod.Post, $"{Edit}/{deleted}/restore", "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_rename_racing_a_save_never_leaves_the_row_and_the_stored_document_with_different_names()
    {
        // Given many timelines, each renamed while an editor holding revision 1 saves
        for (var round = 0; round < 20; round++)
        {
            var id = await CreateAsync("Old" + round);
            var document = WithMarker(await DocumentAsync(id));

            // When both arrive at once
            var rename = Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"New" + round + "\"}");
            var save = Patch(id, 1, document);
            var answers = await Task.WhenAll(rename, save);

            // Then both land and the names agree
            answers.Select(answer => answer.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
            var row = Rows.Find(Project, id)!;
            row.Name.Should().Be("New" + round);
            JsonNode.Parse(row.DocumentJson)!["name"]!.GetValue<string>().Should().Be("New" + round);
        }
    }

    [Theory]
    [InlineData("POST", "", "utf8")]
    [InlineData("POST", "", "surrogate")]
    [InlineData("PUT", "/name", "utf8")]
    [InlineData("PUT", "/name", "surrogate")]
    [InlineData("POST", "/versions", "utf8")]
    [InlineData("POST", "/versions", "surrogate")]
    [InlineData("PUT", "/versions/1/name", "utf8")]
    [InlineData("PUT", "/versions/1/name", "surrogate")]
    [InlineData("POST", "/duplicate", "utf8")]
    [InlineData("POST", "/duplicate", "surrogate")]
    public async Task A_name_that_is_not_valid_text_is_a_400_and_writes_nothing(string method, string suffix, string kind)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var path = suffix.Length == 0 ? Edit : $"{Edit}/{id}{suffix}";

        // When the name holds an invalid UTF-8 byte or a lone surrogate escape
        var response = await SendBytes(new HttpMethod(method), path, UnreadableName(kind));

        // Then the answer is a 400 and nothing was written
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Rows.List(Project).Select(t => t.Name).Should().Equal("Cut");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task The_public_create_with_a_name_that_is_not_valid_text_is_a_400()
    {
        // Given nothing
        // When the public create gets an invalid UTF-8 name
        var response = await _bearer.PostAsync(Public, new ByteArrayContent(UnreadableName("utf8")) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } });

        // Then it is a 400 and nothing exists
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Rows.List(Project).Should().BeEmpty();
    }

    [Theory]
    [InlineData("a\u202Eb")]
    [InlineData("a\u2066b")]
    [InlineData("a\u200Fb")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData("\u200B\u200B")]
    [InlineData("\uFEFF \u2060")]
    public async Task A_name_with_a_bidi_control_a_line_separator_or_only_invisible_characters_is_a_400_on_every_route(string escaped)
    {
        // Given a timeline
        var id = await CreateAsync("Cut");
        var body = "{\"name\":\"" + escaped + "\"}";

        // When the name goes to create, duplicate, rename and both version routes
        var create = await Send(HttpMethod.Post, Edit, body);
        var duplicate = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", body);
        var rename = await Send(HttpMethod.Put, $"{Edit}/{id}/name", body);
        var version = await Send(HttpMethod.Post, $"{Edit}/{id}/versions", body);
        var named = await Send(HttpMethod.Put, $"{Edit}/{id}/versions/1/name", body);

        // Then every one is a 400 and nothing changed
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        rename.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        version.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        named.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Rows.List(Project).Select(t => t.Name).Should().Equal("Cut");
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));
    }

    [Fact]
    public async Task A_name_with_a_joiner_inside_an_emoji_sequence_is_accepted()
    {
        // Given a name with a zero width joiner between two emoji
        var name = "\U0001F469\u200D\U0001F4BB cut";

        // When creating and renaming with it
        var create = await Send(HttpMethod.Post, Edit, new JsonObject { ["name"] = name }.ToJsonString());
        var id = Guid.Parse((await Body(create))["id"]!.GetValue<string>());
        var rename = await Send(HttpMethod.Put, $"{Edit}/{id}/name", new JsonObject { ["name"] = name + "2" }.ToJsonString());

        // Then both are accepted
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Project, id)!.Name.Should().Be(name + "2");
    }

    [Fact]
    public async Task A_save_from_an_editor_that_has_not_seen_the_rename_keeps_the_new_name_in_row_and_document()
    {
        // Given an editor holding revision 1 while the timeline is renamed
        var id = await CreateAsync("Old");
        var stale = await DocumentAsync(id);
        (await Send(HttpMethod.Put, $"{Edit}/{id}/name", "{\"name\":\"New\"}")).StatusCode.Should().Be(HttpStatusCode.OK);

        // When that editor saves its document, which still carries the old name
        var saved = await Patch(id, 1, WithMarker(stale));

        // Then the save applies and the name stays New in the row and in the stored document
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Project, id)!.Name.Should().Be("New");
        (await DocumentAsync(id))["name"]!.GetValue<string>().Should().Be("New");
        (await Body(saved))["document"]!["name"]!.GetValue<string>().Should().Be("New");
    }

    [Fact]
    public async Task The_default_copy_name_is_cut_at_a_grapheme_boundary()
    {
        // Given a name of 192 letters and an emoji that straddles the 193 unit cut
        var id = await CreateAsync(new string('n', 192) + "\U0001F600");

        // When duplicating without a name
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{}");

        // Then the emoji is dropped whole and no half survives
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await Body(response))["name"]!.GetValue<string>().Should().Be(new string('n', 192) + " (copy)");
    }

    [Fact]
    public async Task Duplicate_of_a_stored_document_that_no_longer_validates_is_a_flat_400_and_creates_nothing()
    {
        // Given a stored document with a repeated marker id
        var id = await CreateAsync("Cut");
        var marker = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 5, ["name"] = "Mark" };
        var broken = (await DocumentAsync(id)).DeepClone().AsObject();
        broken["markers"] = new JsonArray(marker.DeepClone(), marker.DeepClone());
        SetDocument(id, broken.ToJsonString());

        // When duplicating it
        var response = await Send(HttpMethod.Post, $"{Edit}/{id}/duplicate", "{}");

        // Then the copy is refused with the violation and only the source exists
        var refused = await Flat(response, HttpStatusCode.BadRequest, "invalid_request");
        refused["message"]!.GetValue<string>().Should().StartWith("The timeline no longer validates: markers[1].id");
        Rows.List(Project).Should().ContainSingle();
    }

    [Fact]
    public async Task At_the_timeline_limit_create_duplicate_and_the_public_create_are_a_named_400_until_one_is_deleted()
    {
        // Given a project holding the maximum number of timelines
        var first = Guid.Empty;
        for (var index = 0; index < TimelineLimits.MaxTimelinesPerProject; index++)
        {
            var id = Guid.NewGuid();
            first = index == 0 ? id : first;
            var document = TimelineDocuments.Blank(Project, id, "t" + index);
            Rows.Insert(new TimelineRecord(id, Project, "t" + index, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        }

        // When creating, duplicating and creating through the public API
        var create = await Send(HttpMethod.Post, Edit, "{\"name\":\"more\"}");
        var duplicate = await Send(HttpMethod.Post, $"{Edit}/{first}/duplicate", "{}");
        var publicCreate = await _bearer.PostAsync(Public, new StringContent("{\"name\":\"more\"}", Encoding.UTF8, "application/json"));

        // Then each is a 400 with the named code and the count is unchanged
        var refused = await Flat(create, HttpStatusCode.BadRequest, "timeline_limit_reached");
        refused["message"]!.GetValue<string>().Should().Be("This project already has 500 timelines. Delete one to add another.");
        await Flat(duplicate, HttpStatusCode.BadRequest, "timeline_limit_reached");
        publicCreate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await publicCreate.Content.ReadAsStringAsync()).Should().Contain("timeline_limit_reached");
        Rows.List(Project).Should().HaveCount(TimelineLimits.MaxTimelinesPerProject);

        // And deleting one frees a place
        (await Send(HttpMethod.Delete, $"{Edit}/{first}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await Send(HttpMethod.Post, Edit, "{\"name\":\"more\"}")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_save_more_than_two_minutes_after_the_last_one_snapshots_the_replaced_revision_as_idle()
    {
        // Given a timeline at revision 2
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // When saving within two minutes
        (await Patch(id, 2, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // Then no idle checkpoint exists
        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));

        // And when the last save is three minutes old, the next one keeps revision 3 as idle
        SetUpdatedAt(id, DateTimeOffset.UtcNow.AddMinutes(-3));
        (await Patch(id, 3, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Snapshots(id).Should().Equal((1, "milestone", (string?)null), (3, "idle", (string?)null));
    }

    [Fact]
    public async Task Every_twentieth_revision_is_kept_as_a_milestone()
    {
        // Given a timeline at revision 19
        var id = await CreateAsync("Cut");
        for (var revision = 1; revision < 19; revision++)
        {
            (await Patch(id, revision, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        Rows.Snapshots(id).Should().ContainSingle().Which.Should().Be((1, "milestone", (string?)null));

        // When the save that makes revision 20 lands
        (await Patch(id, 19, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // Then revision 20 is kept as a milestone
        Rows.Snapshots(id).Should().Equal((1, "milestone", (string?)null), (20, "milestone", (string?)null));
    }

    [Fact]
    public async Task The_automatic_checkpoints_are_capped_at_two_hundred_and_the_oldest_go_first()
    {
        // Given two hundred automatic checkpoints of an older age and a named one
        var id = await CreateAsync("Cut");
        (await Patch(id, 1, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var index = 0; index < 200; index++)
        {
            InsertSnapshotAt(id, 100 + index, "idle", null, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(index));
        }

        InsertSnapshotAt(id, 400, "named", "Keep", new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero));

        // When a save after a pause adds one more
        SetUpdatedAt(id, DateTimeOffset.UtcNow.AddMinutes(-3));
        (await Patch(id, 2, WithMarker(await DocumentAsync(id)))).StatusCode.Should().Be(HttpStatusCode.OK);

        // Then the oldest automatic one is gone, the new one and the named one are kept
        var revisions = Rows.Snapshots(id).Select(row => row.Revision).ToList();
        revisions.Should().NotContain(100);
        revisions.Should().Contain([1, 2, 101, 299, 400]);
        Rows.Snapshots(id).Count(row => row.Revision != 1 && row.Name is null).Should().Be(200);
    }

    private static string SettingsBody(string name, int width, int height) =>
        new JsonObject
        {
            ["name"] = name,
            ["settings"] = new JsonObject
            {
                ["width"] = width,
                ["height"] = height,
                ["rate"] = new JsonObject { ["num"] = 24, ["den"] = 1 },
                ["sampleRate"] = 48000,
                ["pixelAspect"] = new JsonObject { ["num"] = 1, ["den"] = 1 },
                ["aspectPolicy"] = "fit",
                ["startTimecodeFrames"] = 0,
            },
        }.ToJsonString();

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? body = "{}")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body ?? string.Empty, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", _server.Handshake.Url);
        return _cookie.SendAsync(request);
    }

    private void Fill(int count)
    {
        for (var index = Rows.List(Project).Count; index < count; index++)
        {
            var id = Guid.NewGuid();
            var document = TimelineDocuments.Blank(Project, id, "t" + index);
            Rows.Insert(new TimelineRecord(id, Project, "t" + index, JsonSerializer.Serialize(document, EditTimelineJson.Options), 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        }
    }

    private Task<HttpResponseMessage> SendBytes(HttpMethod method, string path, byte[] body)
    {
        var request = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } } };
        request.Headers.Add("Origin", _server.Handshake.Url);
        return _cookie.SendAsync(request);
    }

    private static byte[] UnreadableName(string kind) =>
        kind == "utf8"
            ? [.. "{\"name\":\""u8, 0xFF, 0xFE, .. "\"}"u8]
            : "{\"name\":\"\\ud800\"}"u8.ToArray();

    private void SetDocument(Guid id, string documentJson)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE timelines SET document_json = $document WHERE id = $id";
        command.Parameters.AddWithValue("$document", documentJson);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery().Should().Be(1);
    }

    private void SetUpdatedAt(Guid id, DateTimeOffset at)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE timelines SET updated_at = $at WHERE id = $id";
        command.Parameters.AddWithValue("$at", at.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery().Should().Be(1);
    }

    private void InsertSnapshotAt(Guid id, int revision, string cause, string? name, DateTimeOffset at)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO timeline_snapshots (timeline_id, revision, document_json, cause, name, created_at) SELECT id, $r, document_json, $cause, $name, $at FROM timelines WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$r", revision);
        command.Parameters.AddWithValue("$cause", cause);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", at.ToString("O"));
        command.ExecuteNonQuery().Should().Be(1);
    }

    private Task<HttpResponseMessage> Patch(Guid id, int baseRevision, JsonObject document) =>
        Send(
            HttpMethod.Patch,
            $"{Edit}/{id}",
            new JsonObject
            {
                ["baseRevision"] = baseRevision,
                ["ops"] = new JsonArray(),
                ["document"] = document.DeepClone(),
            }.ToJsonString());

    private async Task<Guid> CreateAsync(string name)
    {
        var response = await _bearer.PostAsync(Public, new StringContent(new JsonObject { ["name"] = name }.ToJsonString(), Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["id"]!.GetValue<string>());
    }

    private async Task<JsonObject> DocumentAsync(Guid id) =>
        JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}"))!["document"]!.AsObject();

    private static JsonObject WithMarker(JsonObject document)
    {
        var copy = document.DeepClone().AsObject();
        copy["markers"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 5, ["name"] = "Mark" });
        return copy;
    }

    private static async Task<JsonObject> Body(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

    private static async Task<JsonObject> Flat(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text.Length > 300 ? text[..300] : text);
        var body = JsonNode.Parse(text)!.AsObject();
        body.ContainsKey("error").Should().BeFalse();
        body["code"]!.GetValue<string>().Should().Be(code);
        body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        return body;
    }

    private void SetDeleted(Guid id, DateTimeOffset at)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE timelines SET deleted_at = $at WHERE id = $id";
        command.Parameters.AddWithValue("$at", at.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery().Should().Be(1);
    }

    private void InsertSnapshot(Guid id, int revision, string cause, string? name)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO timeline_snapshots (timeline_id, revision, document_json, cause, name, created_at) SELECT id, $r, document_json, $cause, $name, $at FROM timelines WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$r", revision);
        command.Parameters.AddWithValue("$cause", cause);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery().Should().Be(1);
    }

    private static string[] HostedKeys(object dto) =>
        [.. JsonSerializer.SerializeToNode(dto, dto.GetType(), HostedJson)!.AsObject().Select(p => p.Key)];

    private static string[] Keys(JsonObject node) => [.. node.Select(p => p.Key)];

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
