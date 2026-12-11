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
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class HostedAnchoredEditorTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private static readonly JsonSerializerOptions HostedJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-qa-" + Guid.NewGuid().ToString("N"));
    private string _root = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _bearer = null!;
    private HttpClient _cookie = null!;
    private string _projectId = null!;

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
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, uiDirectory: ui);
        _bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var projects = JsonNode.Parse(await _bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _projectId = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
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
    public async Task List_item_keys_are_the_hosted_summary_keys_and_the_fixture_types()
    {
        // Given one live timeline
        await CreateAsync("One");

        // When listing through the editor route
        var item = JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray().Single()!.AsObject();

        // Then keys and types are hosted's and the fixture's
        var hosted = HostedKeys(new EditTimelineSummaryResponse(Guid.NewGuid(), "n", 1, null, At, At));
        Keys(item).Should().BeEquivalentTo(hosted);
        var fixture = Fixture("edit-timelines.json").AsArray()[0]!.AsObject();
        Keys(item).Should().BeEquivalentTo(Keys(fixture));
        foreach (var (key, value) in fixture)
        {
            Kind(item[key]).Should().Be(Kind(value), key);
        }

        item["id"]!.GetValue<string>().Should().Be(item["id"]!.GetValue<string>().ToLowerInvariant());
        item["updatedAt"]!.GetValue<string>().Should().EndWith("Z");
    }

    [Fact]
    public async Task Lists_order_updatedAt_descending_then_id_as_lowercase_ordinal_on_both_skins()
    {
        // Given one newest, five tied and one oldest timeline
        var newest = await CreateAsync("Newest");
        var tied = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            tied.Add(await CreateAsync("Tied" + i));
        }

        var oldest = await CreateAsync("Oldest");
        SetColumn("timelines", "updated_at", newest, "2026-03-01T00:00:00.0000000+00:00");
        foreach (var id in tied)
        {
            SetColumn("timelines", "updated_at", id, "2026-02-01T00:00:00.0000000+00:00");
        }

        SetColumn("timelines", "updated_at", oldest, "2026-01-01T00:00:00.0000000+00:00");

        // When listing through both skins
        var editor = JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();
        var pub = JsonNode.Parse(await _bearer.GetStringAsync(Public))!["data"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToList();

        // Then newest first, ties by ordinal id string
        var expected = new List<string> { newest.ToString("D") };
        expected.AddRange(tied.Select(t => t.ToString("D")).Order(StringComparer.Ordinal));
        expected.Add(oldest.ToString("D"));
        editor.Should().Equal(expected);
        pub.Should().Equal(expected);
    }

    [Fact]
    public void Guid_CompareTo_never_disagrees_with_the_lowercase_ordinal_string_order()
    {
        // Given random pairs and high-bit edge pairs
        var pairs = Enumerable.Range(0, 20000).Select(_ => (A: Guid.NewGuid(), B: Guid.NewGuid())).ToList();
        pairs.Add((Guid.Parse("7fffffff-0000-0000-0000-000000000000"), Guid.Parse("80000000-0000-0000-0000-000000000000")));
        pairs.Add((Guid.Parse("00000000-7fff-0000-0000-000000000000"), Guid.Parse("00000000-8000-0000-0000-000000000000")));
        pairs.Add((Guid.Parse("00000000-0000-7fff-0000-000000000000"), Guid.Parse("00000000-0000-8000-0000-000000000000")));
        pairs.Add((Guid.Parse("00000000-0000-0000-7f00-000000000000"), Guid.Parse("00000000-0000-0000-8000-000000000000")));

        // When comparing each pair both ways
        var disagreements = pairs.Count(p => Math.Sign(p.A.CompareTo(p.B)) != Math.Sign(string.CompareOrdinal(p.A.ToString("D"), p.B.ToString("D"))));

        // Then no pair orders differently
        disagreements.Should().Be(0);
    }

    [Fact]
    public async Task Trash_window_is_exclusive_at_exactly_thirty_days_newest_deletion_first()
    {
        // Given deletions at exactly 30d, 30d-1ms, 1h and a live one
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var exact = await CreateAsync("Exact");
        var inside = await CreateAsync("Inside");
        var recent = await CreateAsync("Recent");
        await CreateAsync("Live");
        MarkDeleted(exact, now - TimeSpan.FromDays(30));
        MarkDeleted(inside, now - TimeSpan.FromDays(30) + TimeSpan.FromMilliseconds(1));
        MarkDeleted(recent, now - TimeSpan.FromHours(1));

        // When listing the trash at that instant
        var trash = Rows.ListDeleted(Project, now);

        // Then exactly 30 days is out, newest deletion first
        trash.Select(t => t.Id).Should().Equal(recent, inside);
        TimelineStore.TrashWindow.Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task State_deleted_is_case_insensitive_and_answers_hosted_trash_keys_and_purgesAt()
    {
        // Given deletions 1h, 29d, 30d+1h and 31d ago and a live one
        var recent = await CreateAsync("Recent");
        var older = await CreateAsync("Older");
        var outside = await CreateAsync("Outside");
        var farOut = await CreateAsync("FarOut");
        var live = await CreateAsync("Live");
        var now = DateTimeOffset.UtcNow;
        MarkDeleted(recent, now - TimeSpan.FromHours(1));
        MarkDeleted(older, now - TimeSpan.FromDays(29));
        MarkDeleted(outside, now - TimeSpan.FromDays(30) - TimeSpan.FromHours(1));
        MarkDeleted(farOut, now - TimeSpan.FromDays(31));

        // When listing ?state=DELETED and the live list
        var trash = JsonNode.Parse(await _cookie.GetStringAsync(Edit + "?state=DELETED"))!.AsArray();
        var list = JsonNode.Parse(await _cookie.GetStringAsync(Edit))!.AsArray();

        // Then two inside the window, purgesAt = deletedAt + 30d
        trash.Select(t => t!["id"]!.GetValue<string>()).Should().Equal(recent.ToString("D"), older.ToString("D"));
        var hosted = HostedKeys(new EditTimelineSummaryResponse(Guid.NewGuid(), "n", 1, null, At, At, At, At));
        foreach (var item in trash)
        {
            Keys(item!.AsObject()).Should().BeEquivalentTo(hosted);
            var deletedAt = DateTime.Parse(item["deletedAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind);
            var purgesAt = DateTime.Parse(item["purgesAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind);
            (purgesAt - deletedAt).Should().Be(TimeSpan.FromDays(30));
        }

        list.Select(t => t!["id"]!.GetValue<string>()).Should().Equal(live.ToString("D"));
        list.Should().OnlyContain(t => !t!.AsObject().ContainsKey("deletedAt") && !t.AsObject().ContainsKey("purgesAt"));
    }

    [Fact]
    public async Task Get_keys_are_the_hosted_get_response_keys_and_the_fixture()
    {
        // Given a timeline
        var id = await CreateAsync("One");

        // When reading it through the editor route
        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}"))!.AsObject();

        // Then keys are hosted GET's and the fixture's
        var hosted = HostedKeys(new EditTimelineResponse(Guid.NewGuid(), Guid.NewGuid(), "n", 1, null!, null, At, At, CanEdit: true, UnplacedAnchors: []));
        Keys(body).Should().BeEquivalentTo(hosted);
        var fixture = Fixture("edit-timeline.json").AsObject();
        Keys(body).Should().BeEquivalentTo(Keys(fixture));
        foreach (var (key, value) in fixture)
        {
            Kind(body[key]).Should().Be(Kind(value), key);
        }
    }

    [Fact]
    public async Task Editor_patch_refuses_in_hosted_order_flat_and_writes_nothing()
    {
        // Given a timeline at revision 1
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var before = Counts(id);
        var hugeDocument = document.DeepClone().AsObject();
        hugeDocument["name"] = new string('n', TimelineLimits.MaxDocumentBytes + 10);
        var hugeOps = "[\"" + new string('x', TimelineLimits.MaxOpsBytes) + "\"]";
        var badId = document.DeepClone().AsObject();
        badId["id"] = Guid.NewGuid().ToString();

        // When each refusal also carries every later fault
        var notFound = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{Guid.NewGuid()}", "[]");
        var notObject = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", "[]");
        var docTooLarge = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(0, hugeDocument, hugeOps).ToJsonString());
        var opsTooLarge = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Raw(0, hugeOps));
        var noBase = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Raw(0, "[]"));
        var stale = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Raw(9, "[]"));
        var nullDocument = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Raw(1, "[]"));
        var violated = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, badId, "[]").ToJsonString());

        // Then each is its step, flat, and nothing was written
        await Flat(notFound, HttpStatusCode.NotFound, "not_found");
        await Flat(notObject, HttpStatusCode.BadRequest, "invalid_request");
        (await Flat(docTooLarge, HttpStatusCode.RequestEntityTooLarge, "payload_too_large"))["maxDocumentBytes"]!.GetValue<int>().Should().Be(TimelineLimits.MaxDocumentBytes);
        (await Flat(opsTooLarge, HttpStatusCode.RequestEntityTooLarge, "payload_too_large"))["maxOpsBytes"]!.GetValue<int>().Should().Be(TimelineLimits.MaxOpsBytes);
        (await Violations(noBase)).Should().Equal("baseRevision");
        var conflict = await Flat(stale, HttpStatusCode.Conflict, "conflict");
        conflict["currentRevision"]!.GetValue<int>().Should().Be(1);
        Keys(conflict).Should().Contain(HostedKeys(new EditTimelineConflictResponse(1)));
        Keys(conflict).Should().Contain(Keys(Fixture("patch-conflict.json").AsObject()));
        (await Violations(nullDocument)).Should().Equal("document");
        (await Violations(violated)).Should().Contain("id");
        Counts(id).Should().Be(before);
    }

    [Fact]
    public async Task Public_patch_refuses_in_the_same_order_in_the_envelope_and_writes_nothing()
    {
        // Given a timeline at revision 1
        var id = await CreateAsync("Cut");
        var document = await DocumentAsync(id);
        var before = Counts(id);
        var hugeDocument = document.DeepClone().AsObject();
        hugeDocument["name"] = new string('n', TimelineLimits.MaxDocumentBytes + 10);
        var hugeOps = "[\"" + new string('x', TimelineLimits.MaxOpsBytes) + "\"]";
        var badId = document.DeepClone().AsObject();
        badId["id"] = Guid.NewGuid().ToString();
        var withSet = Body(1, document, "[]");
        withSet["changeSetId"] = Guid.NewGuid().ToString();

        // When each refusal is sent on the public skin
        var notFound = await Send(_bearer, HttpMethod.Patch, $"{Public}/{Guid.NewGuid()}", "[]");
        var notObject = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", "[]");
        var setRefused = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", withSet.ToJsonString());
        var docTooLarge = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Body(0, hugeDocument, hugeOps).ToJsonString());
        var opsTooLarge = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Raw(0, hugeOps));
        var noBase = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Raw(0, "[]"));
        var stale = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Raw(9, "[]"));
        var nullDocument = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Raw(1, "[]"));
        var violated = await Send(_bearer, HttpMethod.Patch, $"{Public}/{id}", Body(1, badId, "[]").ToJsonString());

        // Then same statuses in the envelope, nothing written
        (await Envelope(notFound, HttpStatusCode.NotFound))["code"]!.GetValue<string>().Should().Be("not_found");
        (await Envelope(notObject, HttpStatusCode.BadRequest))["code"]!.GetValue<string>().Should().Be("invalid_request");
        (await Envelope(setRefused, HttpStatusCode.BadRequest))["code"]!.GetValue<string>().Should().Be("invalid_request");
        (await Envelope(docTooLarge, HttpStatusCode.RequestEntityTooLarge))["maxDocumentBytes"]!.GetValue<int>().Should().Be(TimelineLimits.MaxDocumentBytes);
        (await Envelope(opsTooLarge, HttpStatusCode.RequestEntityTooLarge))["maxOpsBytes"]!.GetValue<int>().Should().Be(TimelineLimits.MaxOpsBytes);
        (await Envelope(noBase, HttpStatusCode.BadRequest)).ToJsonString().Should().Contain("baseRevision");
        (await Envelope(stale, HttpStatusCode.Conflict))["currentRevision"]!.GetValue<int>().Should().Be(1);
        (await Envelope(nullDocument, HttpStatusCode.BadRequest)).ToJsonString().Should().Contain("\"document\"");
        (await Envelope(violated, HttpStatusCode.BadRequest)).ToJsonString().Should().Contain("\"id\"");
        Counts(id).Should().Be(before);
    }

    [Fact]
    public async Task Accept_on_commit_accepts_a_pending_set_of_this_timeline_on_its_base()
    {
        // Given a pending set staged against revision 1
        var id = await CreateAsync("Cut");
        var set = await StageAsync(id, 1);

        // When saving with it
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(await DocumentAsync(id)), "[]", set).ToJsonString());

        // Then revision 2 and the set is accepted
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["revision"]!.GetValue<int>().Should().Be(2);
        SetStatus(id, set).Should().Be("accepted");
    }

    [Fact]
    public async Task Accept_on_commit_leaves_a_set_staged_on_another_base_and_the_write_goes_on()
    {
        // Given a set on revision 1 and the timeline at revision 2
        var id = await CreateAsync("Cut");
        var set = await StageAsync(id, 1);
        (await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(await DocumentAsync(id)), "[]").ToJsonString())).StatusCode.Should().Be(HttpStatusCode.OK);
        SetColumn("change_sets", "status", set, "pending");

        // When saving revision 2 with that set
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(2, WithMarker(await DocumentAsync(id)), "[]", set).ToJsonString());

        // Then it saves and the set is not accepted
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Rows.Find(Project, id)!.Revision.Should().Be(3);
        SetStatus(id, set).Should().NotBe("accepted");
    }

    [Fact]
    public async Task Accept_on_commit_leaves_a_set_of_another_timeline()
    {
        // Given a pending set of another timeline
        var id = await CreateAsync("Cut");
        var other = await CreateAsync("Other");
        var set = await StageAsync(other, 1);

        // When saving this timeline with it
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(await DocumentAsync(id)), "[]", set).ToJsonString());

        // Then it saves and the other set stays pending
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        SetStatus(other, set).Should().Be("pending");
    }

    [Fact]
    public async Task Accept_on_commit_leaves_an_expired_set()
    {
        // Given a pending row whose expiry has passed
        var id = await CreateAsync("Cut");
        var set = await StageAsync(id, 1);
        SetColumn("change_sets", "expires_at", set, DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));

        // When saving with it
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(await DocumentAsync(id)), "[]", set).ToJsonString());

        // Then it saves and the set is not accepted
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        SetStatus(id, set).Should().NotBe("accepted");
    }

    [Fact]
    public async Task Accept_on_commit_leaves_a_set_that_is_no_longer_pending()
    {
        // Given a rejected set
        var id = await CreateAsync("Cut");
        var set = await StageAsync(id, 1);
        SetColumn("change_sets", "status", set, "rejected");

        // When saving with it
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", Body(1, WithMarker(await DocumentAsync(id)), "[]", set).ToJsonString());

        // Then it saves and the set stays rejected
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        SetStatus(id, set).Should().Be("rejected");
    }

    [Fact]
    public async Task A_change_set_seen_that_is_not_a_whole_number_is_a_flat_400_and_writes_nothing()
    {
        // Given changeSetSeen sent as a string
        var id = await CreateAsync("Cut");
        var before = Counts(id);
        var body = Body(1, WithMarker(await DocumentAsync(id)), "[]", Guid.NewGuid());
        body["changeSetSeen"] = "two";

        // When saving
        var response = await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", body.ToJsonString());

        // Then flat invalid_request and nothing written
        await Flat(response, HttpStatusCode.BadRequest, "invalid_request");
        Counts(id).Should().Be(before);
    }

    [Fact]
    public async Task History_matches_hosted_keys_and_the_fixture_for_a_new_timeline()
    {
        // Given a new timeline
        var id = await CreateAsync("One");

        // When reading its history
        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/history"))!.AsObject();

        // Then it is the fixture with the hosted keys
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditTimelineHistoryResponse(Guid.NewGuid(), 1, [], [1])));
        body["currentRevision"]!.GetValue<int>().Should().Be(1);
        body["entries"]!.AsArray().Should().BeEmpty();
        body["restorableRevisions"]!.AsArray().Select(r => r!.GetValue<int>()).Should().Equal(1);
    }

    [Fact]
    public async Task History_pages_like_hosted_GetHistory()
    {
        // Given revision 250, ops rows 2..250, a snapshot at 30
        var id = await CreateAsync("Long");
        SeedOps(id, 250);
        InsertSnapshot(id, 30, "auto", null);

        // When reading pages
        var first = await History(id, "");
        var big = await History(id, "?limit=500");
        var zero = await History(id, "?limit=0");
        var beforeTen = await History(id, "?before=10&limit=200");
        var beforeTwo = await History(id, "?before=2");

        // Then default 50, cap 200, 0 clamps to 1, before strict
        Revisions(first).Should().Equal(Enumerable.Range(201, 50).Reverse());
        Revisions(big).Should().HaveCount(200).And.StartWith(250);
        Revisions(zero).Should().Equal(250);
        Revisions(beforeTen).Should().Equal(Enumerable.Range(2, 8).Reverse());
        Revisions(beforeTwo).Should().BeEmpty();
        var entry = first["entries"]!.AsArray()[0]!.AsObject();
        Keys(entry).Should().BeEquivalentTo(HostedKeys(new EditTimelineHistoryEntryResponse(1, At, JsonDocument.Parse("[]").RootElement, true)));
        entry["hasSnapshot"]!.GetValue<bool>().Should().BeTrue();
        var page = await History(id, "?before=40&limit=20");
        page["entries"]!.AsArray().Single(e => e!["revision"]!.GetValue<int>() == 30)!["hasSnapshot"]!.GetValue<bool>().Should().BeTrue();
        page["entries"]!.AsArray().Single(e => e!["revision"]!.GetValue<int>() == 31)!["hasSnapshot"]!.GetValue<bool>().Should().BeFalse();
        first["restorableRevisions"]!.AsArray().Select(r => r!.GetValue<int>()).Should().Equal(1, 30, 250);
    }

    [Fact]
    public async Task Restorable_lists_the_current_revision_once_when_it_also_has_a_snapshot()
    {
        // Given revision 5 with a snapshot of revision 5
        var id = await CreateAsync("Snap");
        SeedOps(id, 5);
        InsertSnapshot(id, 5, "named", "Five");

        // When reading history
        var body = await History(id, "");

        // Then 5 is listed once
        body["restorableRevisions"]!.AsArray().Select(r => r!.GetValue<int>()).Should().Equal(1, 5);
    }

    [Fact]
    public async Task Versions_are_newest_revision_first_with_hosted_version_keys()
    {
        // Given snapshots at 1, 2 unnamed and 3 named
        var id = await CreateAsync("Versions");
        SeedOps(id, 3);
        InsertSnapshot(id, 2, "auto", null);
        InsertSnapshot(id, 3, "named", "Cut A");

        // When listing versions
        var versions = JsonNode.Parse(await _cookie.GetStringAsync($"{Edit}/{id}/versions"))!["versions"]!.AsArray();

        // Then 3, 2, 1 with keys hosted can answer
        versions.Select(v => v!["revision"]!.GetValue<int>()).Should().Equal(3, 2, 1);
        var hosted = HostedKeys(new EditTimelineVersionResponse(1, "n", "named", At, At, "x", "person"));
        versions.Should().OnlyContain(v => Keys(v!.AsObject()).All(hosted.Contains));
        versions[0]!["name"]!.GetValue<string>().Should().Be("Cut A");
        versions[1]!.AsObject().ContainsKey("name").Should().BeFalse();
    }

    [Fact]
    public async Task Preferences_default_is_the_fixture_and_the_hosted_keys()
    {
        // Given nothing saved
        // When reading the preferences
        var response = await _cookie.GetAsync("/api/v1/editor/preferences");

        // Then 200 with exactly the fixture
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        JsonNode.DeepEquals(body, Fixture("editor-preferences.json")).Should().BeTrue();
        Keys(body).Should().BeEquivalentTo(HostedKeys(new EditorPreferencesResponse(JsonDocument.Parse("{}").RootElement, JsonDocument.Parse("[]").RootElement, null)));
    }

    [Fact]
    public async Task Preferences_body_over_512_KiB_is_413_even_when_its_fields_are_valid()
    {
        // Given a valid body padded past 512 KiB
        var body = "{\"keymap\":{},\"layouts\":[],\"pad\":\"" + new string('p', 600 * 1024) + "\"}";

        // When saving it
        var response = await Send(_cookie, HttpMethod.Put, "/api/v1/editor/preferences", body);

        // Then flat 413 with the 512 KiB cap, nothing stored
        (await Flat(response, HttpStatusCode.RequestEntityTooLarge, "payload_too_large"))["maxRequestBodyBytes"]!.GetValue<int>().Should().Be(512 * 1024);
        JsonNode.Parse(await _cookie.GetStringAsync("/api/v1/editor/preferences"))!["updatedAt"].Should().BeNull();
    }

    [Fact]
    public async Task Partial_accept_recomputes_the_undo_for_the_seen_prefix_only()
    {
        // Given a pending set of three actions
        var id = await CreateAsync("Undo");
        var set = await StageThreeAsync(id);
        var sets = new ChangeSetStore(Local, Rows);
        var original = sets.Find(id, set)!;
        var originalUndo = JsonNode.Parse(original.UndoJson)!.AsArray();

        // When saving having seen the first action
        var body = Body(1, WithMarker(await DocumentAsync(id)), "[]", set);
        body["changeSetSeen"] = 1;
        (await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", body.ToJsonString())).StatusCode.Should().Be(HttpStatusCode.OK);

        // Then the undos cover one and two actions
        var accepted = sets.Find(id, set)!;
        accepted.UndoJson.Should().NotBe(original.UndoJson);
        var acceptedUndo = JsonNode.Parse(accepted.UndoJson)!.AsArray();
        originalUndo.Should().HaveCount(3);
        acceptedUndo.Should().HaveCount(1);
        var rest = sets.Pending(id).Should().ContainSingle().Subject;
        JsonNode.Parse(rest.UndoJson)!.AsArray().Should().HaveCount(2);
    }

    [Fact]
    public async Task History_negative_limit_clamps_to_one_like_hosted()
    {
        // Given a timeline at revision 5
        var id = await CreateAsync("Clamp");
        SeedOps(id, 5);

        // When asking for limit=-1
        var page = await History(id, "?limit=-1");

        // Then one entry, the newest
        Revisions(page).Should().Equal(5);
    }

    [Fact]
    public async Task Undo_of_a_set_closed_empty_by_seen_zero_is_refused_and_writes_nothing()
    {
        // Given a set closed empty by a seen-zero save
        var id = await CreateAsync("Empty");
        var set = await StageThreeAsync(id);
        var body = Body(1, WithMarker(await DocumentAsync(id)), "[]", set);
        body["changeSetSeen"] = 0;
        (await Send(_cookie, HttpMethod.Patch, $"{Edit}/{id}", body.ToJsonString())).StatusCode.Should().Be(HttpStatusCode.OK);
        var sets = new ChangeSetStore(Local, Rows);
        var closed = sets.Find(id, set)!;

        // When undoing it at the current revision
        var undo = sets.Undo(id, set, 2, "api");

        // Then it is refused, the timeline stays at 2 and the carry pends
        closed.Status.Should().Be("accepted");
        undo.Failure.Should().Be(ChangeSetFailure.UndoUnavailable);
        Rows.Find(Project, id)!.Revision.Should().Be(2);
        sets.Find(id, set)!.UndoneAt.Should().BeNull();
        sets.Pending(id).Should().ContainSingle().Which.BaseRevision.Should().Be(2);
    }

    private async Task<Guid> StageThreeAsync(Guid timeline)
    {
        var ops = new JsonArray([.. Enumerable.Range(0, 3).Select(i => (JsonNode)new JsonObject
        {
            ["type"] = "addMarker",
            ["marker"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 10 + i, ["name"] = "Beat" + i },
        })]);
        var response = await _bearer.PostAsync($"{Public}/{timeline}/ops", Json(new JsonObject { ["baseRevision"] = 1, ["ops"] = ops }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["changeSetId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Preferences_refusal_is_flat_with_the_errors_list()
    {
        // Given a body with the wrong shapes
        // When saving it
        var response = await Send(_cookie, HttpMethod.Put, "/api/v1/editor/preferences", "{\"keymap\":[],\"layouts\":{}}");

        // Then flat invalid_request with errors
        var body = await Flat(response, HttpStatusCode.BadRequest, "invalid_request");
        body["errors"]!.AsArray().Should().NotBeEmpty();
    }

    private async Task<JsonObject> History(Guid id, string query)
    {
        var response = await _cookie.GetAsync($"{Edit}/{id}/history{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, query);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private static List<int> Revisions(JsonObject history) =>
        [.. history["entries"]!.AsArray().Select(e => e!["revision"]!.GetValue<int>())];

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
            $"{Public}/{timeline}/ops",
            Json(new JsonObject { ["baseRevision"] = baseRevision, ["ops"] = new JsonArray(op) }.ToJsonString()));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return Guid.Parse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["changeSetId"]!.GetValue<string>());
    }

    private string SetStatus(Guid timeline, Guid set) => new ChangeSetStore(Local, Rows).Find(timeline, set)!.Status;

    private static JsonObject Body(int baseRevision, JsonObject document, string ops, Guid? changeSetId = null)
    {
        var body = new JsonObject { ["baseRevision"] = baseRevision, ["ops"] = JsonNode.Parse(ops), ["document"] = document.DeepClone() };
        if (changeSetId is { } set)
        {
            body["changeSetId"] = set.ToString("D");
            body["changeSetSeen"] = 1;
        }

        return body;
    }

    private static string Raw(int baseRevision, string ops) =>
        $"{{\"baseRevision\":{baseRevision},\"ops\":{ops},\"document\":null}}";

    private static JsonObject WithMarker(JsonObject document)
    {
        var copy = document.DeepClone().AsObject();
        copy["markers"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["frame"] = 5, ["name"] = "Mark" });
        return copy;
    }

    private async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string body)
    {
        var request = new HttpRequestMessage(method, path) { Content = Json(body) };
        request.Headers.Add("Origin", _server.Handshake.Url);
        return await client.SendAsync(request);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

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

    private static async Task<JsonObject> Envelope(HttpResponseMessage response, HttpStatusCode status)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text.Length > 300 ? text[..300] : text);
        return JsonNode.Parse(text)!["error"]!.AsObject();
    }

    private static async Task<List<string>> Violations(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        var array = JsonNode.Parse(text)!.AsArray();
        array.Should().OnlyContain(v => Keys(v!.AsObject()).Order(StringComparer.Ordinal).SequenceEqual(new[] { "message", "path" }));
        return [.. array.Select(v => v!["path"]!.GetValue<string>())];
    }

    private (long Timelines, long Ops, long Snapshots, int Revision) Counts(Guid id)
    {
        using var connection = Local.Open();
        long Count(string table)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            return (long)command.ExecuteScalar()!;
        }

        return (Count("timelines"), Count("timeline_ops"), Count("timeline_snapshots"), Rows.Find(Project, id)!.Revision);
    }

    private void SetColumn(string table, string column, Guid id, string value)
    {
        using var connection = Local.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {table} SET {column} = $value WHERE id = $id";
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery().Should().Be(1);
    }

    private void MarkDeleted(Guid id, DateTimeOffset at) => SetColumn("timelines", "deleted_at", id, at.ToString("O"));

    private void SeedOps(Guid id, int revision)
    {
        using var connection = Local.Open();
        using var transaction = connection.BeginTransaction();
        for (var r = 2; r <= revision; r++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO timeline_ops (timeline_id, revision, ops_json, author, created_at) VALUES ($id, $r, '[]', 'qa', $at)";
            insert.Parameters.AddWithValue("$id", id.ToString());
            insert.Parameters.AddWithValue("$r", r);
            insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            insert.ExecuteNonQuery();
        }

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE timelines SET revision = $r WHERE id = $id";
        update.Parameters.AddWithValue("$id", id.ToString());
        update.Parameters.AddWithValue("$r", revision);
        update.ExecuteNonQuery();
        transaction.Commit();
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

    private static JsonValueKind Kind(JsonNode? node) => node?.GetValueKind() ?? JsonValueKind.Null;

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
